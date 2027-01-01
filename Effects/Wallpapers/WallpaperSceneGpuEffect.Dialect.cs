using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading;
using Vortice.Direct3D12;
using Vortice.DXGI;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private sealed record DialectBinding(ulong UniformAddress, uint Original, uint Repeat, uint Raw, uint Destination,
        int LightingOffset, bool Cropped = false, CloneUniforms? CloneData = null);

    // Dynamic PSOs are local to the device and scene. The global driver cache
    // retains built-ins only, so rotating third-party scenes cannot grow it.
    private Dictionary<(string Key, Format Target), ID3D12PipelineState>? _dialectPipelines;
    private ID3D12RootSignature? _dialectRoot;
    private ID3D12Resource? _uniforms;
    private Vector4* _mappedUniforms;
    private List<MaterialUpdate>? _materialUpdates;
    private bool _materialPending, _materialsStarted;
    private const int UniformStride = ShaderCompiler.DialectUniformSize / 16;
    private const int ResolutionStart = WallpaperDialectHlsl.MaxConstants;
    private const int CropStart = ResolutionStart + 4;
    private sealed record MaterialUpdate(int Offset, WallpaperDialect Inputs, Vector4[] Values, bool Mesh = false);
    private int _uniformCount;
    private bool _shaderNeedsCursor;
    private bool _pointerContinuous;
    private Vector2 _shaderPointer = new(.5f);
    private Vector2 _previousPointer = new(.5f);
    private float _frameTime;
    private bool? _dialectAvailable;
    internal int NativeSubstitutions { get; private set; }
    internal int UnavailableLayers { get; private set; }

    internal bool NativePlanSelected { get; private set; }

    // Preflight the exact render-target variants before any uploads or persistent
    // state. A driver can reject a PSO even when the shader model is supported.
    private bool PrepareDialectPipelines(ID3D12Device device, WallpaperScene source)
    {
        foreach (var layer in source.Layers)
        for (int i = 0; i < layer.Passes.Length; i++)
        {
            var pass = layer.Passes[i];
            var ops = (pass as WallpaperSequence)?.Operators;
            for (int j = 0; j < (ops?.Length ?? 1); j++)
            {
                if ((ops?[j] ?? pass) is not WallpaperDialect op) continue;
                if (op.LitInput && (i != 0 || ops != null || layer.Passes.Length < 2 ||
                    layer.Lighting is not { Legacy: true } || layer.LocalSize == null ||
                    layer.Skin != null || layer.Quad != null || layer.Source != WallpaperLayerSource.Image))
                    throw new InvalidDataException("Source lighting requires a single first-stage image read.");
                var graph = pass.Graph ?? throw new InvalidDataException("Missing shader graph.");
                if (graph.Steps.Length != (ops?.Length ?? 1) || graph.Steps[j].Output != j + 1 ||
                    graph.Resources.Length != graph.Steps.Length + 1)
                    throw new InvalidDataException("Invalid shader resource table.");
                var output = graph.Resources[graph.Steps[j].Output];
                int width = layer.EffectWidth;
                int height = layer.EffectHeight;
                if (!output.TryResolve(width, height, out var spec)) throw new InvalidDataException("Shader target.");
                bool terminal = i == layer.Passes.Length - 1 && j == graph.Steps.Length - 1;
                if (op.TerminalMask)
                {
                    if (!terminal || ops != null || !op.HasNativeTerminalMask &&
                        !WallpaperScene.ProjectedRecurrence(layer, op, layer.Passes.Length == 1))
                        throw new InvalidDataException("Unsupported masked shader terminal.");
                }
                var format = terminal ? Format.R16G16B16A16_Float : StorageFormat(spec.Format);
                if (TryDialectPipeline(device, op, format, terminal && (layer.Skin != null || layer.Quad != null),
                    terminal ? layer.ImageDepth : default) == null)
                    return false;
                if (i == layer.Passes.Length - 2 && layer.Passes[^1] is WallpaperSequence { ProjectedReads: not null } &&
                    TryDialectPipeline(device, op, Format.R16G16B16A16_Float, false, default) == null)
                    return false;
            }
        }
        return true;
    }

    // Run once on the renderer's cold worker. Re-lower the whole project so
    // masks, dynamic bindings and draw budgets all refer to the same plan.
    private void SelectNativePlan(string path, CancellationToken cancellation)
    {
        DisposeDialects();
        try
        {
            var source = _source!;
            var replacement = WallpaperBitmapDecoder.LoadCandidateAsync(path, cancellation, allowDialect: false,
                properties: source.PropertyPlan?.Source)
                .GetAwaiter().GetResult();
            if (!WallpaperBitmapDecoder.TryAdoptNativePlan(source, replacement, cancellation))
                throw new InvalidDataException("Wallpaper changed during device initialization.");
            _source = replacement;
            NativePlanSelected = true;
            AppLog.Info($"Wallpaper native plan: {source.Layers.Length} to {replacement.Layers.Length} layers on this device.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or InvalidDataException)
        {
            // Keep the validated snapshot. Only previously admitted native
            // operations are safe substitutes if the project disappeared.
            AppLog.Caught(e, "Cannot refresh native wallpaper plan.");
        }
    }

    // A driver may reject a combined PSO while accepting each original.
    // Retry the original admission order once, before allocating uploads,
    // starting scripts or publishing a new property stream.
    private bool TrySeparatePrograms(ID3D12Device device, string path, CancellationToken token)
    {
        if (_source is not { SharedImagePrograms: true } current) return false;
        DisposeDialects();
        _dialectAvailable = null;
        try
        {
            var candidate = WallpaperBitmapDecoder.LoadCandidateAsync(path, token, allowDialect: true,
                properties: current.PropertyPlan?.Source, shareImagePrograms: false).GetAwaiter().GetResult();
            if (!WallpaperBitmapDecoder.TryAdoptNativePlan(current, candidate, token)) return false;
            _source = candidate;
            _mixedDepth = candidate.MixedDepth;
            return PrepareGraph(device);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or InvalidDataException)
        {
            AppLog.Caught(e, "Cannot refresh separate wallpaper programs.");
            return false;
        }
    }

    private ID3D12PipelineState? TryDialectPipeline(ID3D12Device device, WallpaperDialect op, Format format, bool skin,
        WallpaperImageDepth depth)
    {
        if (op.Program is not { } program) throw new InvalidDataException("Missing shader program.");
        if (_mixedDepth && depth.Enabled)
        {
            if (op.CanvasProgram == null || op.LitInput) return null;
            program = op.CanvasProgram;
            const WallpaperDialectStage stage = WallpaperDialectStage.CanvasImage;
            string source = ShaderCompiler.DialectSource(op.Instructions, op.Constants.Length,
                op.TextureMask, op.Samples, stage);
            if (program.Key != Convert.ToHexString(ShaderCompiler.DialectFingerprint(source, stage)))
                throw new InvalidDataException("Stale canvas depth shader.");
        }
        try
        {
            _dialectAvailable ??= device.CheckHighestShaderModel(ShaderModel.Model6_0) >= ShaderModel.Model6_0;
            if (!_dialectAvailable.Value) return null;
            return DialectPipeline(device, program, format, skin, depth);
        }
        catch (SharpGen.Runtime.SharpGenException ex) when ((ex.HResult is
            unchecked((int)0x80070057) or unchecked((int)0x80004001) or unchecked((int)0x887A0004)
            or unchecked((int)0x80004005)) && !device.DeviceRemovedReason.Failure)
        {
            // A driver rejecting a supported program is not device loss.
            // Do not put the host into its device recreation/backoff loop.
            AppLog.Caught(ex, "Wallpaper shader pipeline unsupported on this device.");
            _dialectAvailable = false;
            return null;
        }
    }

    private Pass BuildDialect(ID3D12Device device, Dictionary<WallpaperPixels, int> loaded, Pass draw,
        WallpaperDialect op, ReadOnlySpan<Input> bindings, bool rawOutput, WallpaperCloneLayout cloneLayout = default)
    {
        if (op.Program is not { } program || op.Textures.Length != 4 || bindings.Length != 4 ||
            bindings[0].Width == 0 || op.CropCapture != (bindings[0].CaptureExtent != default) ||
            op.TerminalMask != (op.OpacityMask != null) || op.TimeOffset != null ||
            op.TerminalMask && ((op.TextureMask & 8) != 0 || draw.Output != null || !draw.TerminalMask) ||
            _uniformCount >= WallpaperTargetPool.Capacity)
            throw new InvalidDataException("Invalid shader bindings.");
        var stage = op.LitInput ? WallpaperDialectStage.LitImage : WallpaperDialectStage.Image;
        var shared = op.Reservation is { Selector: >= 0 } reservation ? reservation : null;
        string source = shared != null ? shared.Source(op) :
            ShaderCompiler.DialectSource(op.Instructions, op.Constants.Length, op.TextureMask, op.Samples, stage);
        if (program.Key != Convert.ToHexString(ShaderCompiler.DialectFingerprint(source, stage)))
            throw new InvalidDataException("Stale compiled shader.");
        _shaderNeedsCursor |= Array.Exists(op.Instructions, static instruction =>
            instruction.Op is WallpaperOpcode.Pointer or WallpaperOpcode.PreviousPointer);

        Span<Vector4> data = stackalloc Vector4[UniformStride];
        data.Clear();
        // Dynamic updates only write op.Constants.Length authored registers.
        // The same immutable selector is therefore visible to the entire draw.
        if (shared != null) data[WallpaperDialectHlsl.MaxConstants - 1].X = shared.Selector;
        for (int i = 0; i < op.Constants.Length; i++)
        {
            var v = op.Constants[i];
            if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z) || !float.IsFinite(v.W))
                throw new InvalidDataException("Non-finite material constant.");
            data[i] = v;
        }
        uint original = 0, repeat = 0, raw = 0;
        Span<int> slots = stackalloc int[4];
        slots.Fill(draw.Source);
        for (int slot = 0; slot < slots.Length; slot++)
        {
            var input = bindings[slot];
            var pixels = op.Textures[slot];
            uint bit = 1u << slot;
            if ((input.Width > 0 && pixels != null) || (input.Width > 0 || pixels != null) != ((op.TextureMask & bit) != 0))
                throw new InvalidDataException("Missing or ambiguous texture.");
            if (pixels != null)
            {
                if (pixels.Atlas != null || pixels.Stream != null) throw new InvalidDataException();
                slots[slot] = Upload(device, loaded, pixels);
                if (pixels.StraightAlpha)
                {
                    raw |= bit;
                    if ((pixels.TextureFlags & 2) == 0) repeat |= bit;
                }
                var size = pixels.MipSource ?? (pixels.Width, pixels.Height);
                data[ResolutionStart + slot] = new(size.Width, size.Height, size.Width, size.Height);
                if (pixels.StoredWidth != pixels.Width || pixels.StoredHeight != pixels.Height)
                    data[CropStart + slot] = new(pixels.X, pixels.Y, -pixels.Width, pixels.Height);
            }
            else if (input.Width > 0)
            {
                slots[slot] = input.Slot;
                data[ResolutionStart + slot] = new(input.Width, input.Height, input.Width, input.Height);
                // ReadSlot clamps a positive crop to the outer texel centers.
                // Preserve the authored resolution even on a larger allocation.
                if (input.CaptureExtent != default && input.CaptureExtent != Vector2.One)
                    data[CropStart + slot] = new(0, 0, input.CaptureExtent.X, input.CaptureExtent.Y);
                if (input.Original) original |= bit;
                if (input.Spec.Repeat || slot == 0 && input.Original && op.RepeatSource) repeat |= bit;
                if (input.Raw) raw |= bit;
            }
        }

        if (_uniforms == null)
        {
            int entries = WallpaperTargetPool.Capacity;
            if (_source?.DynamicPlan is { } plan &&
                Array.Exists(plan.Templates, static t => t.CloneLayout.Enabled))
            {
                _cloneCapacity = plan.Limit;
                entries += _cloneCapacity;
            }
            _uniforms = device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
                ResourceDescription.Buffer(checked((ulong)entries * ShaderCompiler.DialectUniformSize)),
                ResourceStates.GenericRead);
            _mappedUniforms = _uniforms.Map<Vector4>(0);
            _cloneBase = _uniforms.GPUVirtualAddress + WallpaperTargetPool.Capacity * ShaderCompiler.DialectUniformSize;
        }
        int index = _uniformCount++;
        data.CopyTo(new Span<Vector4>(_mappedUniforms + index * UniformStride, UniformStride));
        CloneUniforms? clone = null;
        if (op.HasDynamicInputs)
        {
            // Retain only live bindings and immutable defaults. Pixel buffers,
            // source declarations and program bytes can die after initialization.
            var inputs = op with
            {
                Textures = [], Instructions = [], NativeFallback = null, Graph = null, Program = null, Reservation = null,
                OpacityMask = null, TerminalMask = false, CanvasProgram = null
            };
            if (cloneLayout.Enabled)
            {
                clone = new(data.ToArray(), CloneBindings(cloneLayout.Slots!, op.Bindings));
                inputs = inputs with { Bindings = Array.FindAll(op.Bindings, static b => b.Script == null) };
            }
            if (inputs.HasDynamicInputs)
                (_materialUpdates ??= []).Add(new(index * UniformStride, inputs, clone?.Data ?? new Vector4[op.Constants.Length]));
        }
        ulong address = _uniforms.GPUVirtualAddress + (ulong)index * ShaderCompiler.DialectUniformSize;
        Format format = draw.Output is { } target ? StorageFormat(target.Spec.Format) : Format.R16G16B16A16_Float;
        uint destination = draw.Output == null ? 1u : rawOutput || format != Format.R8G8B8A8_UNorm ? 2u : 0u;
        if (op.LitInput && (original != 1 || (raw & 1) != 0 || (repeat & 1) != 0 ||
            draw.Output == null || CropStart + 8 > UniformStride || _meshes == null))
            throw new InvalidDataException("Invalid source lighting layout.");
        return draw with
        {
            Source = slots[0], Mask = slots[1], PhaseMap = slots[2],
            OpacityMap = op.TerminalMask ? draw.OpacityMap : slots[3],
            Dialect = new(address, original, repeat, raw, destination,
                op.LitInput ? index * UniformStride + CropStart + 4 : -1, data[CropStart].Z > 0, clone)
        };
    }

    private void AdvanceMaterials(ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        if (_materialUpdates == null) return;
        foreach (var update in _materialUpdates)
            update.Inputs.UpdateConstants(update.Values, _seconds, _scripts, left, right);
        _materialPending = _materialsStarted = true;
    }

    private void UploadMaterials()
    {
        // PrepareFrame can run before the preceding fence. Only publish the
        // staged constants once BeginCommands has drained that submission.
        if (!_materialPending) return;
        foreach (var update in _materialUpdates!)
        {
            if (update.Mesh) _meshes!.WriteUniforms(update.Offset, update.Values);
            else update.Values.AsSpan().CopyTo(new Span<Vector4>(_mappedUniforms + update.Offset, update.Values.Length));
        }
        _materialPending = false;
    }

    private ID3D12PipelineState DialectPipeline(ID3D12Device device, WallpaperDialectCompiler.Program program, Format format,
        bool skin, WallpaperImageDepth depth)
    {
        _dialectPipelines ??= [];
        var key = ($"WallpaperScene/dialect-v{ShaderCompiler.DialectVersion}/root6/projection-v5/{(skin ? "skin" : "quad")}/" +
            $"{depth.Test}/{depth.Write}/" + program.Key, format);
        if (_dialectPipelines.TryGetValue(key, out var state)) return state;
        _dialectRoot ??= device.CreateRootSignature(new RootSignatureDescription1(RootSignatureFlags.None,
            [new RootParameter1(new RootConstants(0, 0, ShaderCompiler.DialectRootVectors * 4), ShaderVisibility.All),
             TextureRegister(0), TextureRegister(1), TextureRegister(2), TextureRegister(3),
             new RootParameter1(RootParameterType.ConstantBufferView, new RootDescriptor1(1, 0), ShaderVisibility.Pixel),
             new RootParameter1(RootParameterType.ShaderResourceView, new RootDescriptor1(4, 0), ShaderVisibility.Vertex),
             new RootParameter1(RootParameterType.ConstantBufferView, new RootDescriptor1(2, 0), ShaderVisibility.Pixel),
             TextureRegister(5)],
            [Sampler(0, TextureAddressMode.Clamp), Sampler(1, TextureAddressMode.Wrap)]));
        state = device.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
        {
            RootSignature = _dialectRoot,
            VertexShader = skin ? ShaderCompiler.Compile(WallpaperShaderSource.SkinVertex, "SkinVS", "vs_6_0")
                : ShaderCompiler.Compile(ShaderCompiler.DialectVertex, "DialectVS", "vs_6_0"),
            PixelShader = program.Bytecode,
            PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
            RenderTargetFormats = [format],
            SampleDescription = new(1, 0),
            SampleMask = uint.MaxValue,
            BlendState = format == Format.R16G16B16A16_Float
                ? new BlendDescription(Blend.One, Blend.InverseSourceAlpha, Blend.One, Blend.InverseSourceAlpha)
                : BlendDescription.Opaque,
            RasterizerState = new() { CullMode = CullMode.None, FillMode = FillMode.Solid, DepthClipEnable = false },
            DepthStencilFormat = depth.Enabled ? Format.D32_Float : Format.Unknown,
            DepthStencilState = new DepthStencilDescription
            {
                DepthEnable = depth.Enabled, StencilEnable = false,
                DepthWriteMask = depth.Write ? DepthWriteMask.All : DepthWriteMask.Zero,
                DepthFunc = depth.Test ? ComparisonFunction.LessEqual : ComparisonFunction.Always
            }
        });
        _dialectPipelines.Add(key, state);
        return state;

        static StaticSamplerDescription Sampler(uint register, TextureAddressMode mode) =>
            new(register, Filter.MinMagMipLinear, mode, mode, mode, 0, 0, ComparisonFunction.Never,
                StaticBorderColor.TransparentBlack, 0, float.MaxValue, ShaderVisibility.Pixel, 0);
    }

    private void RecordDialect(ID3D12GraphicsCommandList commands, GpuDescriptorHandle descriptors,
        in Pass pass, DialectBinding binding, Vector4 frame, Vector4* constants, SkinDraw? skin, int depthProbes,
        int quadOffset, int background, ulong uniformAddress)
    {
        constants[3] = new((float)(_seconds % (5 * 86400)), BitConverter.UInt32BitsToSingle(binding.Original),
            BitConverter.UInt32BitsToSingle(binding.Repeat), BitConverter.UInt32BitsToSingle(binding.Destination));
        constants[4] = new(_shaderPointer, _previousPointer.X, _previousPointer.Y);
        constants[5] = new(_size.OutputWidth, _size.OutputHeight,
            (float)_size.OutputWidth / _size.OutputHeight, _frameTime);
        var parallax = _camera?.NormalizedPosition ?? new Vector2(.5f);
        constants[6] = new(BitConverter.UInt32BitsToSingle(binding.Raw), parallax.X, parallax.Y, depthProbes);
        constants[7] = frame;
        commands.SetGraphicsRootSignature(_dialectRoot!);
        if (pass.Output == null) commands.SetPipelineState(pass.TargetPipeline!);
        commands.SetGraphicsRoot32BitConstants(0, ShaderCompiler.DialectRootVectors * 4, constants, 0);
        commands.SetGraphicsRootDescriptorTable(1, descriptors + pass.Source * _stride);
        commands.SetGraphicsRootDescriptorTable(2, descriptors + pass.Mask * _stride);
        commands.SetGraphicsRootDescriptorTable(3, descriptors + pass.PhaseMap * _stride);
        commands.SetGraphicsRootDescriptorTable(4, descriptors + pass.OpacityMap * _stride);
        commands.SetGraphicsRootDescriptorTable(8, descriptors + background * _stride);
        commands.SetGraphicsRootConstantBufferView(5, uniformAddress);
        if (binding.LightingOffset >= 0)
            commands.SetGraphicsRootConstantBufferView(7, _meshes!.CameraAddress(false));
        if (pass.Output == null && skin != null) DrawSkin(commands, skin, 6);
        else
        {
            if (pass.Output == null && quadOffset >= 0)
                commands.SetGraphicsRootShaderResourceView(6,
                    _skinBuffer!.GPUVirtualAddress + (ulong)(quadOffset * sizeof(SkinCorner)));
            commands.DrawInstanced(4, 1, 0, 0);
        }
        commands.SetGraphicsRootSignature(_root);
        if (pass.Output is { } target)
            commands.ResourceBarrierTransition(target.Texture, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
        else commands.SetPipelineState(_pipeline);
    }

    private void DisposeDialects()
    {
        if (_dialectPipelines != null)
        {
            foreach (var state in _dialectPipelines.Values) GpuGraphics.DisposeResource(state);
            _dialectPipelines.Clear();
        }
        if (_mappedUniforms != null)
        {
            _uniforms!.Unmap(0);
            _mappedUniforms = null;
        }
        _materialUpdates?.Clear();
        GpuGraphics.DisposeResource(_uniforms);
        GpuGraphics.DisposeResource(_dialectRoot);
        _uniforms = null;
        _dialectRoot = null;
    }
}
