using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Vortice.Direct3D12;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private SceneOrder? _order;
    private Layer[] _templates = [];
    private TemplateMetrics[] _metrics = [];
    private ParticleEmitter[][] _dynamicEmitters = [];
    private double _dynamicFocalScale;
    internal int DynamicBudgetSkips { get; private set; }
    internal int UnavailableTemplates { get; private set; }
    internal int MaskedTemplateFallbacks { get; private set; }
    private ulong _cloneBase;
    private int _cloneCapacity;

    private readonly record struct CloneBinding(int Register, int Mask, int Offset, int Width);
    private sealed record CloneUniforms(Vector4[] Data, CloneBinding[] Bindings);

    private static CloneBinding[] CloneBindings(WallpaperCloneSlot[] slots, WallpaperMaterialBinding[] bindings)
    {
        var result = new List<CloneBinding>();
        foreach (var binding in bindings)
        {
            if (binding.Script is not { } script) continue;
            int index = Array.FindIndex(slots, slot => slot.Index == script.Index);
            if (index < 0 || slots[index].Width != binding.Width) throw new InvalidDataException();
            result.Add(new(binding.Slot, 1 << index, slots[index].Offset, binding.Width));
        }
        return result.ToArray();
    }

    // Called after BeginCommands has retired the previous frame. Snapshot
    // indices are unique for the whole submission, even after a reorder.
    private ulong WriteCloneUniforms(CloneUniforms clone, int index, in WallpaperCloneValues material)
    {
        if ((uint)index >= (uint)_cloneCapacity) throw new InvalidDataException();
        var destination = new Span<Vector4>(_mappedUniforms + (WallpaperTargetPool.Capacity + index) * UniformStride,
            UniformStride);
        // Stage from normal memory, never read back the upload heap. This
        // also restores the packet selector, crop, sizes and failed defaults.
        clone.Data.AsSpan().CopyTo(destination);
        foreach (ref readonly var binding in clone.Bindings.AsSpan())
        {
            if ((material.Mask & binding.Mask) == 0) continue;
            var register = clone.Data[binding.Register];
            for (int i = 0; i < binding.Width; i++) register[i] = material.Lane(binding.Offset + i);
            destination[binding.Register] = register;
        }
        return _cloneBase + (ulong)index * ShaderCompiler.DialectUniformSize;
    }

    private readonly record struct TemplateMetrics(Vector2 Cell, Vector2 AdvancePerPoint, int Samples = 1, int Scratch = 0,
        WallpaperScriptPose? Parent = null, WallpaperJoint? Attachment = null, WallpaperFont? Font = null,
        bool Justify = false);

    // The worker publishes a validated permutation of *declarations*. Some
    // declarations have no draws, others have a whole ordered particle family.
    // Bucket only draw indices, preserving the exact emitter and buffer ownership.
    private sealed class SceneOrder
    {
        private readonly int[] _declaration, _heads, _next;
        internal readonly int[] Draws;

        internal SceneOrder(WallpaperLayer[] layers, int count, int limit)
        {
            if (count is < 0 or > 4096 || limit is < 0 or > WallpaperDynamicPlan.MaximumLayers)
                throw new InvalidDataException();
            _declaration = new int[layers.Length];
            _heads = new int[count + limit];
            _next = new int[layers.Length];
            Draws = new int[layers.Length + limit];
            for (int i = 0; i < layers.Length; i++)
            {
                int index = layers[i].SourceIndex;
                if ((uint)index >= count) throw new InvalidDataException();
                _declaration[i] = index;
            }
        }

        internal int Resolve(WallpaperScriptPlayer player, ReadOnlySpan<WallpaperDynamicLayer> live)
        {
            // Zero denotes an empty slot, positive values are static draw index + 1
            // and negative values are complemented indices in the current snapshot.
            _heads.AsSpan().Clear();
            for (int i = _declaration.Length - 1; i >= 0; i--)
            {
                int order = player.LayerOrderAt(_declaration[i]);
                if (order < 0) continue;
                _next[i] = _heads[order];
                _heads[order] = i + 1;
            }
            for (int i = 0; i < live.Length; i++) _heads[live[i].Order] = ~i;
            int count = 0;
            foreach (int head in _heads)
            {
                if (head < 0) Draws[count++] = head;
                else
                    for (int cursor = head; cursor != 0; cursor = _next[cursor - 1])
                        Draws[count++] = cursor - 1;
            }
            return count;
        }
    }

    private void PrepareDynamicLayers(ID3D12Device device, Dictionary<WallpaperPixels, int> loaded, TargetPool targets, WallpaperScene source,
        ref int capacity, int particles)
    {
        if (source.DynamicPlan is not { } plan || source.Scripts.Length == 0 ||
            source.Scripts[0].Topology is not { } topology)
            return;
        _order = new(source.Layers, topology.Movable.Length, plan.Limit);
        _dynamicFocalScale = plan.FocalScale;
        _templates = new Layer[plan.Templates.Length];
        _metrics = new TemplateMetrics[_templates.Length];
        for (int i = 0; i < _templates.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var template = plan.Templates[i];
            var p = template.Pixels;
            int slot = Upload(device, loaded, p);
            var pass = BuildPass(device, loaded, slot, template.Opacity, null, (float)p.Width / p.Height);
            Pass[] passes = [pass with { ReadOriginal = true }];
            if (template.Shader != null)
            {
                var draws = BuildTemplateShader(device, loaded, targets, template, passes[0], out _metrics[i]);
                if (draws != null) passes = draws;
                else if (template is { CanKeepStaticMask: true, Opacity.Mask: not null })
                {
                    MaskedTemplateFallbacks++;
                    NativeSubstitutions++;
                }
                else
                {
                    // Keep the topology index but publish an empty command list.
                    // Every clone is then skipped before projection and drawing.
                    passes = [];
                    UnavailableTemplates++;
                }
            }
            BindImagePipelines(device, passes, template.ImageDepth, skin: false);
            ParticleDraw draw = default;
            if (template.Particle is { } particle)
            {
                if (template.Emitters is <= 0 or > 16 || particle.Count <= 0 ||
                    particle.InstanceSlots > (source.ParticleSlots - particles) / template.Emitters || particle.Parent >= 0 ||
                    particle.Rope != null || particle.Refract) throw new InvalidDataException();
                particles += particle.InstanceSlots * template.Emitters;
                _particleNeedsCursor |= particle.UsesCursor;
                draw = PrepareParticles(device, loaded, particle);
                if (_dynamicEmitters.Length == 0) _dynamicEmitters = new ParticleEmitter[_templates.Length][];
                var pool = _dynamicEmitters[i] = new ParticleEmitter[template.Emitters];
                for (int j = 0; j < pool.Length; j++)
                {
                    // Preserve the template's original seed while moving its upload range.
                    pool[j] = new(particle, capacity - source.ExtraChildSlots, capacity, true, _pathInstances);
                    capacity += particle.InstanceSlots;
                }
            }
            _templates[i] = new(0, 0, 0, 0, 0, 1, null, null, null, null, Vector4.One,
                p.Width, p.Height, p.Atlas, passes, default,
                null, [], template.Brightness, null, new(p.X, p.Y, -p.Width, p.Height), draw, null, null, 0, null, false,
                ImageDepth: ImageDepthState(device, template.ImageDepth, false), Video: _images[slot].Video,
                CullBack: template.CullBack);
            _metrics[i] = _metrics[i] with
            {
                Cell = template.Cell, AdvancePerPoint = template.AdvancePerPoint, Font = template.Font,
                Justify = template.Justify,
                Parent = template.Parent, Attachment = template.Attachment
            };
        }
    }

    // Independent templates can reuse scratch because both draws always execute
    // together. Persistent state and graph history never enter this path.
    private Pass[]? BuildTemplateShader(ID3D12Device device, Dictionary<WallpaperPixels, int> loaded,
        TargetPool targets, WallpaperDynamicTemplate template, Pass source, out TemplateMetrics metrics)
    {
        metrics = default;
        var shader = template.Shader!;
        if (_uniformCount >= WallpaperTargetPool.Capacity ||
            TryDialectPipeline(device, shader, Vortice.DXGI.Format.R16G16B16A16_Float, false, template.ImageDepth)
                is not { } pipeline)
            return null;
        int w = template.Pixels.Atlas?.Width ?? template.Pixels.Width;
        int h = template.Pixels.Atlas?.Height ?? template.Pixels.Height;
        Span<Input> bindings = stackalloc Input[4];
        bindings.Clear();
        bindings[0] = new(source.Source, new(w, h), true);
        int scratch = 0;
        if (template.Opacity != null)
        {
            // Solid layers have a one-texel white source but a logical local
            // framebuffer, which must preserve detail in their opacity mask.
            if (w == 1 && h == 1)
            {
                w = Math.Max(1, (int)template.Size.X);
                h = Math.Max(1, (int)template.Size.Y);
            }
            if ((long)w * h > 1024 * 1024 || targets.TryRentTemplate(new(w, h)) is not { } target)
                return null;
            scratch = w * h;
            source = source with { Output = target };
            bindings[0] = new(target.Slot, target.Spec);
        }
        var draw = BuildPass(device, loaded, bindings[0].Slot, shader, null, (float)w / h);
        var terminal = BuildDialect(device, loaded, draw, shader, bindings, false, template.CloneLayout)
            with { TargetPipeline = pipeline };
        metrics = new(default, default, Math.Max(1, shader.Samples), scratch);
        return scratch == 0 ? [terminal] : [source, terminal];
    }

    // A token survives reordering. Retire absent owners before assigning free
    // slots, so a replacement in the same frame can use the full pool.
    private void RetireEmitters(ReadOnlySpan<WallpaperDynamicLayer> live)
    {
        for (int i = 0; i < _dynamicEmitters.Length; i++)
        {
            if (_dynamicEmitters[i] is not { } pool) continue;
            foreach (var emitter in pool)
            {
                if (emitter.Token == 0) continue;
                bool keep = false;
                foreach (ref readonly var item in live)
                {
                    if (item.Template != i || item.Token != emitter.Token) continue;
                    keep = true;
                    break;
                }
                if (!keep) emitter.Token = 0;
            }
        }
    }

    private ParticleEmitter? BindEmitter(ParticleEmitter[] pool, in WallpaperDynamicLayer item)
    {
        ParticleEmitter? available = null;
        foreach (var emitter in pool)
        {
            if (emitter.Token == item.Token)
            {
                available = emitter;
                break;
            }
            if (emitter.Token == 0) available ??= emitter;
        }
        available?.Bind(item, _dynamicFocalScale, _seconds - Math.Clamp(_frameTime, 1e-6f, .25f));
        return available;
    }

    private sealed partial class ParticleEmitter
    {
        internal int Token { get; set; }
        internal double StartedAt { get; private set; }

        internal void Bind(in WallpaperDynamicLayer item, double focalScale, double start)
        {
            if (Token != item.Token)
            {
                Token = item.Token;
                StartedAt = start;
                ResetPlayback();
                Restart();
            }
            _originZ = item.Origin.Z;
            _scaleZ = item.Scale.Z;
            _tilt = new Vector2(item.Angles.X, item.Angles.Y) * (MathF.PI / 180);
            _instanceColor = Vector3.Clamp(item.Color, Vector3.Zero, Vector3.One);
            _projectionScale = item.Perspective ? focalScale : _config.FocalScale;
        }
    }

    // Bound projected fill, shader sample count and local mask rasterization.
    private bool ProjectDynamic(in WallpaperDynamicLayer item, in TemplateMetrics metrics, bool imageDepth,
        double scale, ref double area, ref long scratch, out double x, out double y, out double w, out double h,
        out WallpaperProjectedQuad? quad, out WallpaperScriptPose.Placement pose)
    {
        quad = null;
        bool text = metrics.Cell.X > 0;
        var size = text ? metrics.AdvancePerPoint * item.PointSize : item.Size;
        pose = item.ResolvePose(_scripts, _seconds, metrics.Parent, metrics.Attachment);
        w = pose.ScaleX * size.X;
        h = pose.ScaleY * size.Y;
        x = pose.X;
        y = _height - pose.Y;
        if (!pose.Visible || item.Alpha <= 0 || w == 0 || h == 0 || text && item.Text.TextLength == 0) return false;
        if (pose.Spatial || _sceneCamera.IsPerspective || _cameraFrame != null || imageDepth)
        {
            quad = WallpaperProjectedQuad.Create(pose.World, size.X, size.Y, item.Anchor,
                item.Perspective ? _overrideCamera : _sceneCamera);
            if (!quad.Value.Valid) return false;
        }
        else if (!text && item.Anchor != Vector2.Zero)
        {
            (x, y) = pose.Transform(size.X * item.Anchor.X, size.Y * item.Anchor.Y);
            y = _height - y;
        }
        var plane = new WallpaperImagePlane(item.Perspective ? _dynamicFocalScale : 0, pose.Z);
        if (!quad.HasValue && plane.NeedsProjection &&
            !plane.Project(_width, _height, _fit ? _height : _size.Height / scale, ref x, ref y, ref w, ref h))
            return false;
        double factor = scale * _zoom;
        double pixels = quad?.PixelBound(_size.Width, _size.Height) ??
            (Math.Abs(w) * factor + 2) * (Math.Abs(h) * factor + 2);
        if (text) pixels *= metrics.Cell.X * metrics.Cell.Y * item.Text.TextLength;
        double cost = Math.Min(text ? item.Text.TextLength : 1, pixels / ((double)_size.Width * _size.Height));
        cost *= Math.Max(1, metrics.Samples);
        if (!(cost <= area) || scratch < metrics.Scratch)
        {
            DynamicBudgetSkips++;
            return false;
        }
        area -= cost;
        scratch -= metrics.Scratch;
        return true;
    }
}
