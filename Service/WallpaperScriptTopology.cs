using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace WinExSpectrumTest.Service;

internal enum WallpaperTemplateKind { Image, Solid, Text, Particle }

internal sealed partial record WallpaperDynamicTemplate(string Key, int? SourceId, Vector2 Size, WallpaperTemplateKind Kind)
{
    internal int[]? LayerSlots { get; init; }
}

// Resources stay on the scene. The interpreter gets only opaque template indices,
// their logical dimensions, and the subset of source IDs which may move or disappear.
internal sealed partial record WallpaperDynamicPlan(WallpaperDynamicTemplate[] Templates, int[] MovableIds, int Limit)
{
    internal const int MaximumLayers = 128;
}

// Cumulative counters prevent duplicated or lost commands when the renderer
// consumes the newest of several completed frames. A stop starts a new epoch.
internal readonly record struct WallpaperParticlePlayback(int Epoch, int State, int Requested)
{
    internal static WallpaperParticlePlayback Read(double epoch, double state, double requested) =>
        new(Counter(epoch), Counter(state, 2), Counter(requested));

    private static int Counter(double n, int max = int.MaxValue) =>
        n >= 0 && n <= max && n == (int)n ? (int)n : throw new InvalidDataException();
}

internal readonly record struct WallpaperDynamicLayer(int Template, int Order, Vector3 Origin, Vector3 Scale, Vector3 Angles,
    Vector2 Size, Vector3 Color, double Alpha, Vector2 ParallaxDepth, Vector2 Anchor, bool Visible,
    WallpaperScript.Value Text, float PointSize, float AlignX, float AlignY, int Token = 0, bool Perspective = false,
    WallpaperParticlePlayback? Playback = null, WallpaperParticleControls? Instance = null,
    WallpaperTextLimits TextLimits = default, WallpaperTextAnchor TextAnchor = default,
    WallpaperCloneValues Material = default)
{
    internal WallpaperScriptPose.Placement ResolvePose(WallpaperScriptPlayer? player, double seconds,
        WallpaperScriptPose? parent, WallpaperJoint? attachment)
    {
        double angle = Angles.Z * (Math.PI / 180);
        var tilt = new Vector2(Angles.X, Angles.Y) * (MathF.PI / 180);
        return parent != null
            ? parent.ChildBasis(player, seconds, attachment).Append(Origin.X, Origin.Y,
                Scale.X, Scale.Y, angle, Visible, Origin.Z, Scale.Z, tilt)
            : new(Origin.X, Origin.Y, Scale.X, Scale.Y, angle, Visible)
                { Z = Origin.Z, ScaleZ = Scale.Z, Tilt = tilt };
    }
}

internal sealed partial record WallpaperScene
{
    internal WallpaperDynamicPlan? DynamicPlan { get; init; }

    private sealed partial class Loader
    {
        private WallpaperDynamicPlan? _dynamicPlan;
        private readonly HashSet<string> _dynamicModels = new(StringComparer.OrdinalIgnoreCase);
        private bool _dynamicRequested;
        private bool _cloneRequested;

        partial void PrepareDynamicPlan(List<WallpaperLayer> layers, IReadOnlyCollection<string> modelKeys,
            ref WallpaperDynamicPlan? plan);

        // Literal resource hints only. Validate and resolve in Loader, never at a
        // script's request. Computed paths can only refer to a preloaded template.
        private void InspectTopology(string source)
        {
            _cloneRequested |= source.Contains("duplicateLayer", StringComparison.Ordinal) ||
                source.Contains("getInitialLayerConfig", StringComparison.Ordinal) ||
                source.Contains("createLayer", StringComparison.Ordinal) &&
                (source.Contains("getLayer(", StringComparison.Ordinal) ||
                    source.Contains("createLayer(thisLayer", StringComparison.Ordinal));
            _dynamicRequested |= source.Contains("createLayer", StringComparison.Ordinal) ||
                source.Contains("duplicateLayer", StringComparison.Ordinal) ||
                source.Contains("destroyLayer", StringComparison.Ordinal) ||
                source.Contains("sortLayer", StringComparison.Ordinal);
            InspectAsset(source, "models/");
            InspectAsset(source, "particles/");
        }

        private void InspectAsset(string source, string prefix)
        {
            var text = source.AsSpan();
            while (_dynamicModels.Count < 16)
            {
                int index = text.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
                if (index < 0) break;
                bool literal = index > 0 && text[index - 1] is '"' or '\'';
                char quote = literal ? text[index - 1] : '\0';
                text = text[(index + prefix.Length)..];
                if (!literal) continue;
                int end = text.IndexOf(quote);
                if (end is < 6 or > 240 || !text[..end].EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                    text[..end].ContainsAny('\r', '\n', '\\')) continue;
                try { _dynamicModels.Add(WallpaperScenePackage.Normalize(prefix + text[..end].ToString())); }
                catch (Exception e) when (IsDeclarationError(e)) { }
            }
        }

        private void ProjectTopology(Utf8JsonWriter json, WallpaperScript first, Dictionary<JsonElement, int> layers)
        {
            if (_dynamicPlan is not { } plan) return;
            if (plan.Limit is < 0 or > WallpaperDynamicPlan.MaximumLayers || plan.Templates.Length > 128 ||
                layers.Count > 4096) throw new InvalidDataException();
            var mutable = new HashSet<int>(plan.MovableIds);
            bool[] flags = new bool[layers.Count];
            var ids = new Dictionary<int, int>();
            foreach (var (item, index) in layers)
            {
                if (WallpaperScriptLayers.Id(item) is not int id || !_namedLayers.ById(id).Equals(item)) continue;
                ids[id] = index;
                flags[index] = mutable.Contains(id);
            }
            first.Topology = new(ids, flags, plan.Limit, plan.Templates.Length,
                Array.ConvertAll(plan.Templates, static t => t.Kind == WallpaperTemplateKind.Particle),
                Array.Exists(plan.Templates, static t => t.Kind == WallpaperTemplateKind.Text),
                Array.ConvertAll(plan.Templates, static t => t.Kind == WallpaperTemplateKind.Text),
                Array.ConvertAll(plan.Templates, static t => t.CloneLayout),
                Array.ConvertAll(plan.Templates, t => t.Kind == WallpaperTemplateKind.Image
                    ? new WallpaperCloneRegion(t.Parent, t.Attachment, plan.FocalScale) : null));
            json.WriteNumber("limit", plan.Limit);
            json.WriteStartArray("movable");
            foreach (bool flag in flags) json.WriteBooleanValue(flag);
            json.WriteEndArray();
            json.WriteStartArray("templates");
            foreach (var template in plan.Templates)
            {
                json.WriteStartObject();
                json.WriteString("key", template.Key);
                if (template.SourceId.HasValue) json.WriteNumber("source", template.SourceId.Value);
                if (template.FontSourceId is int fontSource && ids.TryGetValue(fontSource, out int fontLayer))
                    json.WriteNumber("fontLayer", fontLayer);
                json.WriteNumber("kind", (int)template.Kind);
                if (template.LayerSlots is { } layerSlots)
                {
                    json.WriteStartArray("layerSlots");
                    foreach (int index in layerSlots) json.WriteNumberValue(index);
                    json.WriteEndArray();
                }
                if (template.CloneLayout is { Enabled: true } layout)
                {
                    json.WriteStartArray("materialSlots");
                    foreach (var slot in layout.Slots!) json.WriteNumberValue(slot.Index);
                    json.WriteEndArray();
                }
                if (template.Kind == WallpaperTemplateKind.Image && template.Pixels.Atlas != null)
                    json.WriteBoolean("animatedTexture", true);
                if (template.Pixels.Video?.Controller is { } video) json.WriteNumber("video", video.Index);
                json.WriteNumber("width", template.Size.X);
                json.WriteNumber("height", template.Size.Y);
                json.WriteEndObject();
            }
            json.WriteEndArray();
        }
    }
}

internal sealed partial class WallpaperScript
{
    internal WallpaperTopology? Topology { get; set; }
}

internal sealed record WallpaperTopology(Dictionary<int, int> Indices, bool[] Movable, int Limit, int Templates,
    bool[]? Particles = null, bool HasText = false, bool[]? TextTemplates = null,
    WallpaperCloneLayout[]? Materials = null, WallpaperCloneRegion?[]? Regions = null)
{
    internal int Extra => Movable.Length + Limit * 32;
    internal sealed class Snapshot(WallpaperTopology topology)
    {
        internal readonly int[] Order = new int[topology.Movable.Length];
        internal readonly WallpaperDynamicLayer[] Layers = new WallpaperDynamicLayer[topology.Limit];
        private readonly bool[] _occupied = new bool[topology.Movable.Length + topology.Limit];
        internal int Count { get; private set; }

        internal void CopyFrom(Snapshot other)
        {
            Count = other.Count;
            other.Order.AsSpan().CopyTo(Order);
            other.Layers.AsSpan(0, Count).CopyTo(Layers);
        }

        // Validate every placement, including order uniqueness and stability of
        // non-movable layers. Never dispatch a partially decoded topology.
        internal void Read(ReadOnlySpan<double> source, double instances, char[] textStorage)
        {
            Count = Index(instances, 0, topology.Limit);
            _occupied.AsSpan().Clear();
            int last = -1, total = Count;
            for (int i = 0; i < Order.Length; i++)
            {
                int order = Index(source[i], topology.Movable[i] ? -1 : 0, _occupied.Length - 1);
                Order[i] = order;
                if (order < 0) continue;
                if (_occupied[order]) throw new InvalidDataException();
                _occupied[order] = true;
                if (!topology.Movable[i])
                {
                    if (order <= last) throw new InvalidDataException();
                    last = order;
                }
                total++;
            }
            for (int i = 0; i < Count; i++)
            {
                var v = source.Slice(Order.Length + 32 * i, 32);
                int slot = Index(v[0], 0, topology.Templates - 1);
                int order = Index(v[1], 0, _occupied.Length - 1);
                if (_occupied[order]) throw new InvalidDataException();
                _occupied[order] = true;
                for (int j = 2; j <= 19; j++)
                    if (!(Math.Abs(v[j]) <= 1e7)) throw new InvalidDataException();
                bool particle = topology.Particles?[slot] == true;
                bool label = topology.TextTemplates?[slot] == true;
                if (v[11] is < 0 or > 32768 || v[12] is < 0 or > 32768 ||
                    Math.Abs(v[16]) > 1 || !label && Math.Abs(v[17]) > 1) throw new InvalidDataException();
                WallpaperTextLimits limits = default;
                WallpaperTextAnchor anchor = default;
                if (label)
                {
                    if (!topology.HasText || particle) throw new InvalidDataException();
                    anchor = new(Index(v[17], 0, WallpaperTextAnchor.Count - 1));
                    limits = new(Indexable(v[11], 0, 32768), Index(v[12], 1, 256), Index(v[16], 0, 1) != 0);
                }
                WallpaperParticleControls? instance = null;
                var layout = topology.Materials?[slot] ?? default;
                WallpaperCloneValues material = default;
                if (particle)
                {
                    // v5 uses the particle template's otherwise unused size,
                    // alignment X and text words. Reject mixed RGB sentinels.
                    Vector3? color = v[24] == -1 && v[25] == -1 && v[26] == -1 ? null :
                        new(Indexable(v[24], 0, 1), Indexable(v[25], 0, 1), Indexable(v[26], 0, 1));
                    instance = new(Indexable(v[22], 0, 100), Indexable(v[23], 0, 100),
                        Indexable(v[11], 0, 100), Indexable(v[12], 0, 100), color, Indexable(v[16], 0, 1));
                }
                else if (layout.Enabled)
                {
                    if (label || v[22] != 0) throw new InvalidDataException();
                    material = Uniforms(v[23..], layout.Slots!);
                }
                else if (v[23] != 0 || v[24] != 0 || v[25] != 0 || v[26] != 0) throw new InvalidDataException();
                bool canWriteText = label || topology.TextTemplates == null && topology.HasText;
                int length = particle ? 0 : Index(v[22], 0, canWriteText ? WallpaperScript.Value.WireLimit : 0);
                var text = length == 0 ? new WallpaperScript.Value(0, Size: -1) :
                    WallpaperScript.Value.FromWire(textStorage, i, length);
                int token = Index(v[30], 1, int.MaxValue);
                for (int previous = 0; previous < i; previous++)
                    if (Layers[previous].Token == token) throw new InvalidDataException();
                bool metrics = !particle && !layout.Enabled;
                Layers[i] = new(slot, order, V3(v[2..]), V3(v[5..]), V3(v[8..]),
                    particle || label ? Vector2.One : new((float)v[11], (float)v[12]), V3(v[13..]), Indexable(v[20], 0, 1),
                    new((float)v[18], (float)v[19]), particle || label ? default : new((float)v[16], (float)v[17]),
                    Index(v[21], 0, 1) != 0, text, metrics ? Indexable(v[27], 0, 512) : 0,
                    metrics ? Indexable(v[28], 0, 1) : 0, metrics ? Indexable(v[29], -.5, .5) : 0,
                    token, Index(v[31], 0, 1) != 0,
                    particle ? WallpaperParticlePlayback.Read(v[27], v[28], v[29]) : null, instance, limits, anchor, material);
            }
            if (_occupied.AsSpan(0, total).Contains(false)) throw new InvalidDataException();
        }

        private static WallpaperCloneValues Uniforms(ReadOnlySpan<double> values, WallpaperCloneSlot[] slots)
        {
            int mask = Index(values[6], 0, (1 << slots.Length) - 1);
            int lanes = 0;
            for (int i = 0; i < slots.Length; i++)
                if ((mask & (1 << i)) != 0)
                    lanes |= ((1 << slots[i].Width) - 1) << slots[i].Offset;
            for (int i = 0; i < 6; i++)
                if (!(Math.Abs(values[i]) <= ((lanes & (1 << i)) != 0 ? 1e8 : 0))) throw new InvalidDataException();
            return new(V3(values), V3(values[3..]), mask);
        }

        private static int Index(double n, int min, int max) =>
            n >= min && n <= max && n == (int)n ? (int)n : throw new InvalidDataException();
        private static float Indexable(double n, double min, double max) =>
            n >= min && n <= max ? (float)n : throw new InvalidDataException();
        private static Vector3 V3(ReadOnlySpan<double> values) =>
            new((float)values[0], (float)values[1], (float)values[2]);
    }
}
