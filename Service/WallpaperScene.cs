using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text.Json;
using System.Threading;

namespace WinExSpectrumTest.Service;

/// <summary>Flattens orthographic images and particle emitters in their original draw order.</summary>
internal sealed partial record WallpaperScene
{
    // Including pre-warm, at most 128 * 256 + 4096 * 8 birth attempts across the scene per frame.
    internal static int ParticleBirthLimit(int capacity) => 256 + 8 * capacity;

    internal static WallpaperScene Load(string projectPath, CancellationToken cancellation,
        Func<WallpaperPixels, CancellationToken, WallpaperPixels>? decode = null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!WallpaperLibrary.IsLocalPath(projectPath) || !WallpaperLibrary.IsProjectPath(projectPath))
            throw new InvalidDataException();
        string folder = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        try
        {
            for (var directory = new DirectoryInfo(folder); directory != null; directory = directory.Parent)
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
            using var project = WallpaperLibrary.ReadManifest(folder);
            if (WallpaperLibrary.ReadKind(project.RootElement) != WallpaperKind.Scene ||
                project.RootElement.TryGetProperty("preset", out _)) throw new NotSupportedException();
            string entry = Text(project.RootElement, "file");
            if (!entry.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
            using var assets = new WallpaperScenePackage(folder, entry, cancellation);
            using var scene = assets.ReadJson(entry, scene: true) ?? throw new InvalidDataException();
            using var bound = WallpaperPropertyBindings.Resolve(scene.RootElement, project.RootElement, cancellation);
            return new Loader(assets, cancellation, decode).Parse(bound?.RootElement ?? scene.RootElement, project.RootElement);
        }
        catch (Exception e) when (e is JsonException or EndOfStreamException or ArgumentException)
        {
            throw new InvalidDataException("Invalid wallpaper scene.", e);
        }
    }

    private static JsonElement Field(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;

    private static JsonElement Value(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object ? Field(element, "value") : element;

    private static string Text(JsonElement element, string key) =>
        Value(Field(element, key)) is { ValueKind: JsonValueKind.String } text ? text.GetString()! : "";

    private static double Number(JsonElement element, double fallback = 0) =>
        Value(element) is { ValueKind: JsonValueKind.Number } num && num.TryGetDouble(out double value)
            && double.IsFinite(value) ? value : fallback;

    private static bool Enabled(JsonElement item, string key) => Value(Field(item, key)).ValueKind == JsonValueKind.True;

    private static (double X, double Y, double Z) Vector(JsonElement element, string key, double fallback = 0)
    {
        JsonElement value = Value(Field(element, key));
        if (value.ValueKind == JsonValueKind.Undefined) return (fallback, fallback, fallback);
        Span<double> result = stackalloc double[3];
        int count = 0;
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var component in value.EnumerateArray())
            {
                if (count == 3) break;
                result[count++] = Number(component, double.NaN);
            }
        }
        else if (value.ValueKind == JsonValueKind.String)
        {
            ReadOnlySpan<char> input = value.GetString();
            foreach (var range in input.Split(' '))
            {
                if (range.Start.Value == range.End.Value) continue;
                if (count == 3) break;
                if (!double.TryParse(input[range], NumberStyles.Float, CultureInfo.InvariantCulture, out result[count++]))
                    throw new InvalidDataException();
            }
        }
        if (count < 2) throw new InvalidDataException();
        for (int i = 0; i < count; i++)
            if (!(Math.Abs(result[i]) <= 1_000_000)) throw new InvalidDataException();
        return (result[0], result[1], count > 2 ? result[2] : 0);
    }

    private readonly record struct Pose(double X, double Y, double ScaleX, double ScaleY, double Angle, bool Visible)
    {
        internal double Z { get; init; }
        internal double ScaleZ { get; init; } = 1;
        internal static Pose Identity => new(0, 0, 1, 1, 0, true);
        internal int Direction => ScaleX * ScaleY < 0 ? -1 : 1;

        internal (double X, double Y) Transform(double x, double y)
        {
            var (sin, cos) = Math.SinCos(Angle);
            return (X + cos * ScaleX * x - sin * ScaleY * y, Y + sin * ScaleX * x + cos * ScaleY * y);
        }
    }

    private sealed partial class Loader(WallpaperScenePackage assets, CancellationToken cancellation,
        Func<WallpaperPixels, CancellationToken, WallpaperPixels>? decode = null)
    {
        private readonly Dictionary<int, JsonElement> _objects = [];
        private readonly Dictionary<int, Pose> _parents = [];
        private readonly Dictionary<string, WallpaperPixels?> _textures = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, WallpaperPixels?> _images = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string?> _models = new(StringComparer.OrdinalIgnoreCase);
        // A cropped image can have a very large logical canvas. Bound the total unpacking
        // work separately from retained texture memory, measured in four-byte units.
        private const int MaxImagePixels = 48 * 1024 * 1024;
        private int _remainingLogical = 192 * 1024 * 1024;
        private int _remainingPixels = MaxImagePixels;
        private int _remainingFrames = 2048;
        private WallpaperSceneLimitations _limitations;
        private (int Width, int Height)? _videoSize;
        private byte[]? _video;
        private WallpaperParallax? _parallax;
        private int _remainingParticles = 4096;
        private int _remainingRefractions = 8;
        private int _pendingParticleRoots;
        private double _remainingParticleArea = 16;
        private double _particleFocalScale;

        internal WallpaperScene Parse(JsonElement root, JsonElement project = default)
        {
            int scriptCount = CountScripts(root);
            _defaults = Field(Field(project, "general"), "properties");
            var general = Field(root, "general");
            var projection = Field(general, "orthogonalprojection");
            // In a 2D project, perspective particles use their own vertical field of view.
            double fov = Math.Clamp(Number(Field(general, "perspectiveoverridefov"), 95), .1, 179.9);
            _particleFocalScale = .5 / Math.Tan(fov * Math.PI / 360);
            double width = Number(Field(projection, "width"));
            double height = Number(Field(projection, "height"));
            var objects = Field(root, "objects");
            if (objects.ValueKind != JsonValueKind.Array || objects.GetArrayLength() > 4096)
                throw new NotSupportedException();
            if (width == 0 && height == 0 && Enabled(projection, "auto"))
            {
                // Early auto-projected projects retain the canvas size on the centered background.
                // Preserve the layer's zoom rather than including its scale in the inferred projection.
                foreach (var item in objects.EnumerateArray())
                {
                    if (Text(item, "image").Length == 0 || Field(item, "parent").ValueKind != JsonValueKind.Undefined ||
                        Value(Field(item, "visible")).ValueKind == JsonValueKind.False) continue;
                    var size = Vector(item, "size");
                    var origin = Vector(item, "origin");
                    if (Math.Abs(origin.X * 2 - size.X) <= 1 && Math.Abs(origin.Y * 2 - size.Y) <= 1)
                        (width, height) = (size.X, size.Y);
                    break;
                }
                _limitations |= WallpaperSceneLimitations.Camera;
            }
            if (width is < 1 or > 32768 || height is < 1 or > 32768) throw new NotSupportedException();
            _parallax = ReadParallax(root, general, projection);
            if (Enabled(general, "camerashake")) _limitations |= WallpaperSceneLimitations.Camera;
            if (Enabled(general, "bloom")) _limitations |= WallpaperSceneLimitations.Effect;
            if (_parallax == null && _limitations == WallpaperSceneLimitations.None && Number(Field(general, "zoom"), 1) == 1 &&
                !Enabled(general, "hdr") && IsVideoLayout(objects, width, height))
                _videoSize = ((int)width, (int)height);
            foreach (var item in objects.EnumerateArray())
            {
                if (Field(item, "id") is { ValueKind: JsonValueKind.Number } id && id.TryGetInt32(out int key))
                    _objects.TryAdd(key, item);
                if (Text(item, "particle").Length != 0 && Value(Field(item, "visible")).ValueKind != JsonValueKind.False)
                    _pendingParticleRoots++;
                if (scriptCount != 0) _namedLayers.Register(item);
            }

            var layers = new List<WallpaperLayer>();
            foreach (var item in objects.EnumerateArray())
            {
                cancellation.ThrowIfCancellationRequested();
                if (layers.Count == 128)
                {
                    _limitations |= WallpaperSceneLimitations.Budget;
                    break;
                }
                try
                {
                    if (ReadLayer(item, width, height, layers.Count != 0) is { } layer) layers.Add(layer);
                }
                catch (Exception e) when (e is InvalidDataException or NotSupportedException or JsonException)
                {
                    _limitations |= WallpaperSceneLimitations.MissingAsset;
                }
            }
            if (layers.Count == 0 && _video == null) throw new NotSupportedException();
            if (_parallax != null && !layers.Exists(static layer => layer.ParallaxDepth != Vector2.Zero))
                _parallax = null;
            var scripts = CollectScripts(layers, scriptCount);
            _pendingParticleRoots = 0;
            ExpandChildren(layers, width, height);
            if (assets.BudgetExceeded) _limitations |= WallpaperSceneLimitations.Budget;
            return new((int)width, (int)height, [.. layers])
            {
                ScriptCount = scriptCount,
                Scripts = scripts,
                Limitations = _limitations,
                EmbeddedVideo = _video,
                Parallax = _parallax
            };
        }

        // The video host cannot composite transformed layers. Allow only a single plain full-frame
        // image, with optional sound objects (never played) and the saved visibility value.
        private static bool IsVideoLayout(JsonElement objects, double width, double height)
        {
            JsonElement image = default;
            foreach (var item in objects.EnumerateArray())
            {
                if (Text(item, "image").Length == 0 && Field(item, "sound").ValueKind != JsonValueKind.Undefined)
                    continue;
                if (image.ValueKind != JsonValueKind.Undefined || Text(item, "image").Length == 0) return false;
                image = item;
            }
            if (image.ValueKind != JsonValueKind.Object || Field(image, "parent").ValueKind != JsonValueKind.Undefined ||
                Value(Field(image, "visible")).ValueKind == JsonValueKind.False || Text(image, "alignment") is not ("" or "center") ||
                Number(Field(image, "alpha"), 1) != 1 || Number(Field(image, "brightness"), 1) != 1 ||
                Number(Field(image, "colorBlendMode")) != 0 || Enabled(image, "perspective")) return false;
            var effects = Field(image, "effects");
            if (effects.ValueKind != JsonValueKind.Undefined &&
                (effects.ValueKind != JsonValueKind.Array || effects.GetArrayLength() != 0)) return false;
            foreach (var field in image.EnumerateObject())
                if (field.Name is "angles" or "size" or "origin" or "scale" or "color" or "alpha" or "brightness" &&
                    field.Value.ValueKind == JsonValueKind.Object) return false;
            var size = Vector(image, "size");
            return size.X == width && size.Y == height && Vector(image, "origin") == (width / 2, height / 2, 0)
                && Vector(image, "scale", 1) == (1, 1, 1) && Vector(image, "angles") == (0, 0, 0)
                && Vector(image, "color", 1) == (1, 1, 1);
        }

        private Pose ReadPose(JsonElement item, out Pose parent, int depth = 0, bool dynamicVisibility = false,
            bool particle = false)
        {
            if (depth >= 32) throw new InvalidDataException();
            parent = Pose.Identity;
            if (Field(item, "parent") is { ValueKind: JsonValueKind.Number } id && id.TryGetInt32(out int key)
                && !_parents.TryGetValue(key, out parent))
            {
                if (!_objects.TryGetValue(key, out var node)) throw new InvalidDataException();
                _parents[key] = default; // Hidden until resolved, so a cyclic chain cannot draw.
                _parents[key] = parent = ReadPose(node, out _, depth + 1);
            }
            if (!parent.Visible || !dynamicVisibility && Value(Field(item, "visible")).ValueKind == JsonValueKind.False)
                return default;
            var origin = Vector(item, "origin");
            var scale = Vector(item, "scale", 1);
            var angles = Vector(item, "angles");
            if ((!particle && (angles.X != 0 || angles.Y != 0)) || (parent.ScaleX != parent.ScaleY && angles.Z != 0))
                _limitations |= WallpaperSceneLimitations.Camera;
            var (x, y) = parent.Transform(origin.X, origin.Y);
            return new(x, y, scale.X * parent.ScaleX, scale.Y * parent.ScaleY,
                parent.Angle + parent.Direction * angles.Z, true)
            {
                Z = parent.Z + parent.ScaleZ * origin.Z,
                ScaleZ = parent.ScaleZ * scale.Z
            };
        }

        private WallpaperLayer? ReadLayer(JsonElement item, double canvasWidth, double canvasHeight, bool hasBackdrop)
        {
            if (item.ValueKind != JsonValueKind.Object) return null;
            foreach (var field in item.EnumerateObject())
            {
                if (Field(field.Value, "animation").ValueKind != JsonValueKind.Undefined)
                    _limitations |= WallpaperSceneLimitations.Timeline;
            }
            string image = Text(item, "image");
            if (Text(item, "particle").Length != 0)
                return ReadParticleLayer(item, canvasWidth, canvasHeight);
            if (image.Length == 0)
            {
                if (Field(item, "text").ValueKind == JsonValueKind.Object)
                    return ReadTextLayer(item, canvasHeight);
                _limitations |= WallpaperSceneLimitations.UnsupportedObject;
                return null;
            }
            var bindings = BindLayer(item, false);
            Pose pose = ReadPose(item, out var parent, dynamicVisibility: Array.Exists(bindings, static s => s.Field == WallpaperField.Visible));
            if (!pose.Visible || pose.ScaleX == 0 || pose.ScaleY == 0) return null;
            RememberHoverArea(item, bindings, pose, canvasHeight);
            var alpha = Field(item, "alpha");
            double opacity = Math.Clamp(Number(alpha, 1), 0, 1);
            var fade = ReadAnimation(alpha, "c0", opacity, 1, 0, opacity: true);
            bool dynamicAlpha = Array.Exists(bindings, static s => s.Field == WallpaperField.Alpha);
            if ((opacity == 0 && fade == null && !dynamicAlpha) || IsFullyTransparent(Field(item, "effects"))) return null;
            var size = Vector(item, "size");
            var pixels = ReadImage(image, out var builtin);
            if (builtin != BuiltinLayer.None)
            {
                if (builtin != BuiltinLayer.Solid || !PlainSolid(item, size.X, size.Y) ||
                    (hasBackdrop && opacity == 1 && Math.Abs(size.X * pose.ScaleX) >= canvasWidth &&
                     Math.Abs(size.Y * pose.ScaleY) >= canvasHeight))
                {
                    _limitations |= WallpaperSceneLimitations.UnsupportedObject;
                    return null;
                }
                if (_solid == null)
                {
                    var white = new WallpaperPixels(1, 1, [255, 255, 255, 255], false);
                    if (!ReserveTexture(white)) return null;
                    _solid = white;
                }
                pixels = _solid;
            }
            if (pixels == null)
            {
                if (_video != null) return null;
                throw new InvalidDataException();
            }
            double w = size.X > 0 ? size.X : pixels.Atlas?.Width ?? pixels.Width;
            double h = size.Y > 0 ? size.Y : pixels.Atlas?.Height ?? pixels.Height;
            string alignment = Text(item, "alignment");
            double anchorX = alignment.Contains("left") ? .5 : alignment.Contains("right") ? -.5 : 0;
            double anchorY = alignment.Contains("bottom") ? .5 : alignment.Contains("top") ? -.5 : 0;
            var (x, y) = pose.Transform(w * anchorX, h * anchorY);
            w *= pose.ScaleX;
            h *= pose.ScaleY;
            if (Math.Abs(x) > 1_000_000 || Math.Abs(y) > 1_000_000 ||
                Math.Abs(w) > 262144 || Math.Abs(h) > 262144) throw new InvalidDataException();

            // Scene space is Y-up and angles are radians. The compositor uses Y-down and clockwise degrees.
            const double degrees = -180 / Math.PI;
            double rotation = pose.Angle * degrees;
            var origin = Field(item, "origin");
            var color = Vector(item, "color", 1);
            float brightness = (float)Math.Clamp(Number(Field(item, "brightness"), 1), 0, 100);
            if (Number(Field(item, "colorBlendMode")) != 0)
                _limitations |= WallpaperSceneLimitations.Material;
            var passes = ReadPasses(Field(item, "effects"), pixels.Atlas?.Width ?? pixels.Width,
                pixels.Atlas?.Height ?? pixels.Height, ref opacity, fade != null || dynamicAlpha);
            if (passes == null) return null;
            return new(pixels, x, canvasHeight - y, w, h, rotation, opacity)
            {
                Tint = new Vector3((float)color.X, (float)color.Y, (float)color.Z) * brightness,
                SourceId = WallpaperScriptLayers.Id(item),
                Anchor = new((float)anchorX, (float)anchorY),
                Scripts = bindings,
                Brightness = brightness,
                Passes = passes,
                ParallaxDepth = _parallax != null ? ReadDepth(item) : Vector2.Zero,
                OpacityAnimation = fade,
                RotationAnimation = ReadAnimation(Field(item, "angles"), "c2", rotation,
                    parent.Direction * degrees, parent.Angle * degrees),
                TranslateXAnimation = parent.Angle == 0
                    ? ReadAnimation(origin, "c0", 0, parent.ScaleX, parent.X - pose.X) : null,
                TranslateYAnimation = parent.Angle == 0
                    ? ReadAnimation(origin, "c1", 0, -parent.ScaleY, pose.Y - parent.Y) : null
            };
        }

        private WallpaperLayer? ReadParticleLayer(JsonElement item, double width, double height)
        {
            if (_pendingParticleRoots > 0 && Value(Field(item, "visible")).ValueKind != JsonValueKind.False)
                _pendingParticleRoots--;
            var bindings = BindLayer(item, true);
            var pose = ReadPose(item, out _, dynamicVisibility: Array.Exists(bindings, static s => s.Field == WallpaperField.Visible),
                particle: true);
            if (!pose.Visible || pose.ScaleX == 0 || pose.ScaleY == 0) return null;
            var alpha = Field(Field(item, "instanceoverride"), "alpha");
            double opacity = Math.Clamp(Number(alpha, 1), 0, 1);
            var fade = ReadAnimation(alpha, "c0", opacity, 1, 0, opacity: true);
            if (opacity == 0 && fade == null && !Array.Exists(bindings, static s => s.Field == WallpaperField.Alpha)) return null;
            bool dynamicRate = Array.Exists(bindings, static s => s.Field == WallpaperField.Rate);
            WallpaperParticle? particle;
            try { particle = ReadParticle(item, dynamicRate); }
            catch (NotSupportedException)
            {
                _limitations |= WallpaperSceneLimitations.UnsupportedObject;
                return null;
            }
            if (particle == null) return null;
            var tilt = Vector(item, "angles");
            particle = particle with
            {
                FocalScale = (particle.Flags & 4) != 0 ? _particleFocalScale : 0,
                Tilt = new((float)tilt.X, (float)tilt.Y),
                ScaleZ = pose.ScaleZ,
                OriginZ = pose.Z
            };
            if (Math.Abs(pose.X) > 1_000_000 || Math.Abs(pose.Y) > 1_000_000 || Math.Abs(pose.Z) > 1_000_000 ||
                Math.Abs(pose.ScaleX) > 100 || Math.Abs(pose.ScaleY) > 100 || Math.Abs(particle.ScaleZ) > 100 ||
                particle.Pixels.Stream != null)
            {
                _limitations |= WallpaperSceneLimitations.UnsupportedObject;
                return null;
            }
            particle = ReserveParticle(particle, width, height, pose.ScaleX, pose.ScaleY, dynamicRate);
            if (particle == null) return null;
            // The emitter transform acts on both positions and sprite axes in local particle space.
            var layer = new WallpaperLayer(particle.Pixels, pose.X, height - pose.Y, pose.ScaleX, pose.ScaleY, -pose.Angle * 180 / Math.PI, opacity)
            {
                Particle = particle,
                SourceId = WallpaperScriptLayers.Id(item),
                Scripts = bindings,
                OpacityAnimation = fade,
                ParallaxDepth = _parallax == null ? Vector2.Zero : ReadDepth(item)
            };
            if (_children.ContainsKey(WallpaperScenePackage.Normalize(Text(item, "particle"))))
                _particleOwners.Add(particle, item);
            return layer;
        }

        private WallpaperParticle? ReserveParticle(WallpaperParticle particle, double width, double height,
            double scaleX, double scaleY, bool dynamicRate)
        {
            // Declared maxcount is often orders of magnitude larger than rate * lifetime.
            // A single extreme emitter may not monopolize the instance pool or fill budget.
            var pixels = particle.Pixels;
            double aspect = (double)(pixels.Atlas?.Height ?? pixels.Height) / (pixels.Atlas?.Width ?? pixels.Width);
            double maximumSize = particle.Size.Y;
            if (particle.SizeChange is { } size)
                maximumSize *= Math.Max(1, Math.Max(size.StartValue, size.EndValue));
            if (particle.SecondSizeChange is { } second)
                maximumSize *= Math.Max(1, Math.Max(second.StartValue, second.EndValue));
            if (particle.OscillateSize is { } wobble)
                maximumSize *= Math.Max(1, wobble.Scale.Y);
            double projectedScale = (particle.Flags & 1) != 0 ? 1 : Math.Abs(scaleX * scaleY);
            double area = Math.Min(1, projectedScale * maximumSize * maximumSize *
                aspect * Math.Max(1, particle.TrailMaxLength) / (width * height));
            // Keep headroom for a variable rate. The emitter always enforces the reserved capacity.
            double peak = particle.Lifetime.Y * particle.Rate;
            bool triggered = particle.Trigger != ParticleTrigger.Static;
            double requested = triggered || particle.EmitEveryFrame ? particle.Count :
                Math.Min(particle.Count, Math.Ceiling(peak * (dynamicRate ? 4 : 1)));
            // Reserve slots for later foreground emitters, including connected ropes.
            // Dividing the remainder in half at every layer starved the last few layers.
            int reserve = Math.Min(Math.Min(512, _pendingParticleRoots * 64),
                _remainingParticles * _pendingParticleRoots / (_pendingParticleRoots + 1));
            int live = (int)Math.Min(Math.Min(2048, _remainingParticles - reserve), requested);
            if (area > 0)
            {
                double available = Math.Min(12, _remainingParticleArea);
                if (_pendingParticleRoots > 0)
                {
                    // Spend less of the static fill estimate on broad layers in a dense
                    // scene. Actual clipped coverage is still enforced by the renderer.
                    double share = _remainingParticleArea / (1 + _pendingParticleRoots * .25);
                    double minimum = particle.Rope is { Trail: false } ? 2 * area : area;
                    available = Math.Min(available, Math.Max(minimum, share));
                }
                live = (int)Math.Min(live, Math.Floor(available / area));
            }
            if (particle.Rope is { } rope) live = ReserveRope(rope, live);
            if (live <= 0 || (particle.Refract && _remainingRefractions == 0))
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                return null;
            }
            if (live < requested)
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                double nominal = Math.Min(particle.Count, Math.Ceiling(peak));
                if (!triggered && live < nominal) particle = particle with { Rate = particle.Rate * live / nominal };
            }
            if ((dynamicRate && live < particle.Count) ||
                (dynamicRate ? 100 : 1) * particle.Rate * Math.Max(particle.StartTime, .25) > ParticleBirthLimit(live))
            {
                _limitations |= WallpaperSceneLimitations.Budget;
            }
            particle = particle with { Count = live };
            if (particle.Refract) _remainingRefractions--;
            _remainingParticles -= live;
            _remainingParticleArea -= live * area;
            return particle;
        }

        private enum BuiltinLayer { None, Solid, Composite }
        private WallpaperPixels? _solid;

        // The built-in solid model uses the flat shader with uniform color and alpha.
        // It has no source image. Do not replace a mask, animated control or effect
        // stack with an opaque rectangle when its rendering path is unsupported.
        private static bool PlainSolid(JsonElement item, double width, double height)
        {
            if (width <= 0 || height <= 0 || !Empty(Field(item, "parent")) || Enabled(item, "perspective") ||
                Number(Field(item, "colorBlendMode")) != 0) return false;
            foreach (var field in item.EnumerateObject())
                if (!Empty(Field(field.Value, "script")) || !Empty(Field(field.Value, "animation"))) return false;
            var effects = Field(item, "effects");
            if (Empty(effects)) return true;
            if (effects.ValueKind != JsonValueKind.Array) return false;
            foreach (var effect in effects.EnumerateArray())
                if (Field(effect, "visible").ValueKind != JsonValueKind.False) return false;
            return true;
        }

        private WallpaperPixels? ReadImage(string image, out BuiltinLayer builtin)
        {
            builtin = BuiltinLayer.None;
            string model = WallpaperScenePackage.Normalize(image);
            if (!model.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return Texture(model, image: true);
            // Prefer authored overrides. The other built-in models sample render
            // targets or a nested project, so a missing package entry is expected.
            if (model.StartsWith("models/util/", StringComparison.OrdinalIgnoreCase) && !assets.Contains(model))
            {
                builtin = model.ToLowerInvariant() switch
                {
                    "models/util/solidlayer.json" when !assets.Contains("materials/util/solidlayer.json")
                        => BuiltinLayer.Solid,
                    "models/util/solidlayer.json" or "models/util/composelayer.json" or
                        "models/util/fullscreenlayer.json" or "models/util/projectlayer.json" => BuiltinLayer.Composite,
                    _ => BuiltinLayer.None
                };
                if (builtin != BuiltinLayer.None) return null;
            }
            if (!_models.TryGetValue(model, out string? source))
            {
                _models.Add(model, null);
                using var descriptor = assets.ReadJson(model);
                if (descriptor == null) return null;
                // copybackground selects the initial target only for a passthrough
                // model. Ordinary images start from their own material regardless.
                if (Enabled(descriptor.RootElement, "passthrough"))
                    _limitations |= WallpaperSceneLimitations.Material;
                string materialPath = WallpaperScenePackage.Normalize(Text(descriptor.RootElement, "material"));
                using var material = assets.ReadJson(materialPath);
                if (material == null && materialPath.ToLowerInvariant() is
                    "materials/util/solidlayer_instance.json" or "materials/util/solidlayer_instance_4.json")
                {
                    _models.Remove(model);
                    builtin = BuiltinLayer.Composite;
                    return null;
                }
                if (material == null) return null;
                var passes = Field(material.RootElement, "passes");
                if (passes.ValueKind != JsonValueKind.Array || passes.GetArrayLength() == 0) return null;
                if (passes.GetArrayLength() != 1 || Text(passes[0], "blending") is not ("translucent" or "normal" or "") ||
                    !Text(passes[0], "shader").StartsWith("genericimage", StringComparison.OrdinalIgnoreCase))
                    _limitations |= WallpaperSceneLimitations.Material;
                var textures = Field(passes[0], "textures");
                if (textures.ValueKind != JsonValueKind.Array || textures.GetArrayLength() == 0 ||
                    textures[0].ValueKind != JsonValueKind.String) return null;
                source = WallpaperScenePackage.Normalize(textures[0].GetString()!);
                _models[model] = source;
            }
            return source == null ? null : MaterialTexture(source, image: true);
        }

        private WallpaperPixels? MaterialTexture(string source, bool image = false)
        {
            string name = source.StartsWith("materials/", StringComparison.OrdinalIgnoreCase)
                ? source : "materials/" + source;
            if (IsTexture(name)) return Texture(name, image) ?? Texture(source, image);
            return Texture(name + ".tex", image) ?? Texture(name + ".png", image) ??
                Texture(name + ".jpg", image) ?? Texture(name + ".jpeg", image);
        }

        private static bool IsTexture(string name) => Path.GetExtension(name).ToLowerInvariant()
            is ".tex" or ".png" or ".jpeg" or ".jpg";

        private bool ReserveTexture(WallpaperPixels pixels)
        {
            int bytes = pixels.BlockCompressed ? pixels.Data.Length :
                checked(pixels.StoredWidth * pixels.StoredHeight * pixels.Channels);
            int storage = (bytes + 3) / 4;
            if (storage > _remainingPixels)
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                return false;
            }
            _remainingPixels -= storage;
            return true;
        }

        private WallpaperPixels? Texture(string path, bool image)
        {
            // Only the primary image sampler remaps cropped texels. A mask or particle
            // referencing the same path needs a separate full source in that case.
            if (image && _images.TryGetValue(path, out var cropped)) return cropped;
            if (_textures.TryGetValue(path, out var result)) return result;
            if (!IsTexture(path)) return null;
            int limit = Math.Min(MaxImagePixels, _remainingLogical);
            if (_remainingPixels <= 0 || limit <= 0 || _textures.Count + _images.Count >= 1024)
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                return null;
            }
            var cache = image ? _images : _textures;
            cache.Add(path, null);
            if (assets.TryReadStream(path, Math.Min(_remainingPixels, limit)) is { } streamed)
            {
                _remainingLogical -= checked(streamed.Width * streamed.Height);
                return ReserveTexture(streamed) ? cache[path] = streamed : null;
            }
            var bytes = assets.ReadTexture(path) ?? (path switch
            {
                "materials/util/noise.tex" => WallpaperBuiltinTextures.Read("util/noise", cancellation),
                "materials/util/clouds_256.tex" => WallpaperBuiltinTextures.Read("util/clouds_256", cancellation),
                _ => null
            });
            if (bytes == null) return null;
            if (_videoSize is { } video && (_limitations & WallpaperSceneLimitations.Material) == 0 &&
                WallpaperTexture.TryGetVideo(bytes, video.Width, video.Height, out _video)) return null;
            if (bytes.Length >= 42 && bytes.AsSpan().StartsWith("TEXV"u8) &&
                (BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(22)) & 4) == 0 &&
                (long)BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(34)) *
                BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(38)) > limit)
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                return null;
            }
            result = WallpaperTexture.Decode(bytes, limit, cancellation, blockCompressed: image);
            _remainingLogical -= checked(result.Width * result.Height);
            if (image)
            {
                if (result.Encoded && decode != null) result = decode(result, cancellation);
                result = result.Trim(cancellation);
            }
            if (!ReserveTexture(result)) return null;
            if (result.BlockCompressed || result.StoredWidth != result.Width || result.StoredHeight != result.Height)
                return _images[path] = result;
            if (image) _images.Remove(path);
            return _textures[path] = result;
        }
    }
}
