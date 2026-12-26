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

    // The first layer can request the background even in otherwise plain single-image projects.
    // For encoded images the alpha channel is only available after the platform decoder runs.
    internal WallpaperScene WithDecodedPixels(CancellationToken cancellation)
    {
        if (Layers.Length == 0 || (Limitations & WallpaperSceneLimitations.FirstBackdrop) == 0) return this;
        var layer = Layers[0];
        // Streaming data contains only frame zero. Its alpha cannot attest to later frames.
        if (layer.Pixels.Encoded || layer.Pixels.Stream != null || layer.Opacity != 1 ||
            layer.OpacityAnimation != null || layer.Passes.Length != 0 || layer.Scripts.Length != 0)
            return this;
        byte[] data = layer.Pixels.Data;
        for (int i = 0; i < data.Length; i += 4)
        {
            if ((i & 0xfffff) == 0) cancellation.ThrowIfCancellationRequested();
            if (data[i + 3] != 255) return this;
        }
        return this with { Limitations = Limitations & ~WallpaperSceneLimitations.FirstBackdrop };
    }

    internal static WallpaperScene Load(string projectPath, CancellationToken cancellation)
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
            return new Loader(assets, cancellation).Parse(bound?.RootElement ?? scene.RootElement, project.RootElement);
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
        internal static Pose Identity => new(0, 0, 1, 1, 0, true);
        internal int Direction => ScaleX * ScaleY < 0 ? -1 : 1;

        internal (double X, double Y) Transform(double x, double y)
        {
            var (sin, cos) = Math.SinCos(Angle);
            return (X + cos * ScaleX * x - sin * ScaleY * y, Y + sin * ScaleX * x + cos * ScaleY * y);
        }
    }

    private sealed partial class Loader(WallpaperScenePackage assets, CancellationToken cancellation)
    {
        private readonly Dictionary<int, JsonElement> _objects = [];
        private readonly Dictionary<int, Pose> _parents = [];
        private readonly Dictionary<string, WallpaperPixels?> _textures = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string?> _models = new(StringComparer.OrdinalIgnoreCase);
        private int _remainingPixels = 48 * 1024 * 1024;
        private int _remainingFrames = 2048;
        private WallpaperSceneLimitations _limitations;
        private (int Width, int Height)? _videoSize;
        private byte[]? _video;
        private WallpaperParallax? _parallax;
        private int _remainingParticles = 4096;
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

        private Pose ReadPose(JsonElement item, out Pose parent, int depth = 0, bool dynamicVisibility = false)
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
            if (angles.X != 0 || angles.Y != 0 || (parent.ScaleX != parent.ScaleY && angles.Z != 0))
                _limitations |= WallpaperSceneLimitations.Camera;
            var (x, y) = parent.Transform(origin.X, origin.Y);
            return new(x, y, scale.X * parent.ScaleX, scale.Y * parent.ScaleY,
                parent.Angle + parent.Direction * angles.Z, true);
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
            if (ReadImage(image) is not { } pixels)
            {
                if (_video != null) return null;
                throw new InvalidDataException();
            }
            var size = Vector(item, "size");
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
            if (Enabled(item, "copybackground"))
                _limitations |= hasBackdrop ? WallpaperSceneLimitations.Material : WallpaperSceneLimitations.FirstBackdrop;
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
            var pose = ReadPose(item, out _, dynamicVisibility: Array.Exists(bindings, static s => s.Field == WallpaperField.Visible));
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
            if ((particle.Flags & 4) != 0 && !Empty(Field(item, "parent")))
                _limitations |= WallpaperSceneLimitations.Camera;
            var tilt = Vector(item, "angles");
            // Half turns about X or Y reverse the corresponding in-plane axis and depth.
            // General out-of-plane rotations still need a full 3D billboard transform.
            int flipX = Math.Abs(Math.Abs(tilt.Y) - Math.PI) < .00001 ? -1 : 1;
            int flipY = Math.Abs(Math.Abs(tilt.X) - Math.PI) < .00001 ? -1 : 1;
            pose = pose with { ScaleX = pose.ScaleX * flipX, ScaleY = pose.ScaleY * flipY };
            particle = particle with
            {
                FocalScale = (particle.Flags & 4) != 0 ? _particleFocalScale : 0,
                ScaleZ = Vector(item, "scale", 1).Z * flipX * flipY,
                OriginZ = Vector(item, "origin").Z
            };
            if (Math.Abs(pose.X) > 1_000_000 || Math.Abs(pose.Y) > 1_000_000 ||
                Math.Abs(pose.ScaleX) > 100 || Math.Abs(pose.ScaleY) > 100 || particle.Pixels.Stream != null)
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
            double area = Math.Min(1, Math.Abs(scaleX * scaleY) * maximumSize * maximumSize *
                aspect * Math.Max(1, particle.TrailMaxLength) / (width * height));
            // Keep headroom for a variable rate. The emitter always enforces the reserved capacity.
            double peak = particle.Lifetime.Y * particle.Rate;
            bool triggered = particle.Trigger != ParticleTrigger.Static;
            double requested = triggered || particle.EmitEveryFrame ? particle.Count :
                Math.Min(particle.Count, Math.Ceiling(peak * (dynamicRate ? 4 : 1)));
            // Keep a small share for later foreground emitters when a background
            // starfield would consume every slot. No more than 96 of 4096 are held back.
            int reserve = Math.Min(Math.Min(96, _pendingParticleRoots * 8), _remainingParticles / 2);
            int live = (int)Math.Min(Math.Min(2048, _remainingParticles - reserve), requested);
            if (area > 0) live = (int)Math.Min(live, Math.Floor(Math.Min(12, _remainingParticleArea) / area));
            if (particle.Rope is { } rope) live = ReserveRope(rope, live);
            if (live <= 0)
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
            _remainingParticles -= live;
            _remainingParticleArea -= live * area;
            return particle;
        }

        private WallpaperPixels? ReadImage(string image)
        {
            string model = WallpaperScenePackage.Normalize(image);
            if (!model.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return Texture(model);
            if (!_models.TryGetValue(model, out string? source))
            {
                _models.Add(model, null);
                using var descriptor = assets.ReadJson(model);
                if (descriptor == null) return null;
                using var material = assets.ReadJson(Text(descriptor.RootElement, "material"));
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
            return source == null ? null : MaterialTexture(source);
        }

        private WallpaperPixels? MaterialTexture(string source)
        {
            string name = source.StartsWith("materials/", StringComparison.OrdinalIgnoreCase)
                ? source : "materials/" + source;
            if (IsTexture(name)) return Texture(name) ?? Texture(source);
            return Texture(name + ".tex") ?? Texture(name + ".png") ?? Texture(name + ".jpg") ?? Texture(name + ".jpeg");
        }

        private static bool IsTexture(string name) => Path.GetExtension(name).ToLowerInvariant()
            is ".tex" or ".png" or ".jpeg" or ".jpg";

        private WallpaperPixels? Texture(string path)
        {
            if (_textures.TryGetValue(path, out var result)) return result;
            if (!IsTexture(path)) return null;
            if (_remainingPixels <= 0 || _textures.Count >= 1024)
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                return null;
            }
            _textures.Add(path, null);
            if (assets.TryReadStream(path, _remainingPixels) is { } streamed)
            {
                _remainingPixels -= checked(streamed.Width * streamed.Height);
                return _textures[path] = streamed;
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
                BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(38)) > _remainingPixels)
            {
                _limitations |= WallpaperSceneLimitations.Budget;
                return null;
            }
            result = WallpaperTexture.Decode(bytes, _remainingPixels, cancellation);
            _remainingPixels -= checked(result.Width * result.Height);
            return _textures[path] = result;
        }
    }
}
