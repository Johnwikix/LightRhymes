using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;
using System.Threading;
using Vortice.Direct3D12;
using Vortice.DXGI;
using WinExSpectrumTest.Rendering;
using WinExSpectrumTest.Service;

namespace WinExSpectrumTest.Effects.Wallpapers;

internal sealed unsafe partial class WallpaperSceneGpuEffect
{
    private sealed record DialectBinding(ulong UniformAddress, uint Original, uint Repeat, uint Raw, uint Destination);

    // Dynamic PSOs are local to the device and scene. The global driver cache
    // retains built-ins only, so rotating third-party scenes cannot grow it.
    private Dictionary<(string Key, Format Target), ID3D12PipelineState>? _dialectPipelines;
    private ID3D12RootSignature? _dialectRoot;
    private ID3D12Resource? _uniforms;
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
                var graph = pass.Graph ?? throw new InvalidDataException("Missing shader graph.");
                if (graph.Steps.Length != (ops?.Length ?? 1) || graph.Steps[j].Output != j + 1 ||
                    graph.Resources.Length != graph.Steps.Length + 1)
                    throw new InvalidDataException("Invalid shader resource table.");
                var output = graph.Resources[graph.Steps[j].Output];
                bool capture = layer.Source != WallpaperLayerSource.Image;
                int width = capture ? layer.SourceWidth : layer.Pixels.Atlas?.Width ?? layer.Pixels.Width;
                int height = capture ? layer.SourceHeight : layer.Pixels.Atlas?.Height ?? layer.Pixels.Height;
                if (!output.TryResolve(width, height, out var spec)) throw new InvalidDataException("Shader target.");
                var format = i == layer.Passes.Length - 1 && j == graph.Steps.Length - 1
                    ? Format.R16G16B16A16_Float : StorageFormat(spec.Format);
                if (TryDialectPipeline(device, op, format) == null)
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
            var replacement = WallpaperBitmapDecoder.LoadAsync(path, cancellation, allowDialect: false)
                .GetAwaiter().GetResult();
            cancellation.ThrowIfCancellationRequested();
            if (_source?.Ir is not { } original || replacement.Ir is not { } current ||
                replacement.EmbeddedVideo != null || replacement.NeedsScriptAudio != _source.NeedsScriptAudio ||
                replacement.Width != _width || replacement.Height != _height ||
                original.Entry != current.Entry || original.ContainerVersion != current.ContainerVersion ||
                !SameDeclaration(original.Declaration, current.Declaration) ||
                !SameDeclaration(original.Properties, current.Properties))
                throw new InvalidDataException("Wallpaper changed during device initialization.");
            AppLog.Info($"Wallpaper native plan: {_source.Layers.Length} to {replacement.Layers.Length} layers on this device.");
            _source = replacement;
            NativePlanSelected = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or InvalidDataException)
        {
            // Keep the validated snapshot. Only previously admitted native
            // operations are safe substitutes if the project disappeared.
            AppLog.Caught(e, "Cannot refresh native wallpaper plan.");
        }
    }

    // Optional project properties can be absent on both reads. An undefined
    // element has no backing document and cannot be compared via DeepEquals.
    private static bool SameDeclaration(JsonElement first, JsonElement second) =>
        first.ValueKind == JsonValueKind.Undefined || second.ValueKind == JsonValueKind.Undefined
            ? first.ValueKind == second.ValueKind
            : JsonElement.DeepEquals(first, second);

    private ID3D12PipelineState? TryDialectPipeline(ID3D12Device device, WallpaperDialect op, Format format)
    {
        if (op.Program is not { } program) throw new InvalidDataException("Missing shader program.");
        try
        {
            _dialectAvailable ??= device.CheckHighestShaderModel(ShaderModel.Model6_0) >= ShaderModel.Model6_0;
            if (!_dialectAvailable.Value) return null;
            return DialectPipeline(device, program, format);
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
        WallpaperDialect op, ReadOnlySpan<Input> bindings, bool rawOutput)
    {
        if (op.Program is not { } program || op.Textures.Length != 4 || bindings.Length != 4 ||
            bindings[0].Width == 0 || op.TerminalMask || op.OpacityMask != null || op.TimeOffset != null ||
            _uniformCount >= WallpaperTargetPool.Capacity)
            throw new InvalidDataException("Invalid shader bindings.");
        string source = ShaderCompiler.DialectSource(op.Instructions, op.Constants.Length, op.TextureMask, op.Samples);
        if (program.Key != Convert.ToHexString(ShaderCompiler.DialectFingerprint(source)))
            throw new InvalidDataException("Stale compiled shader.");
        _shaderNeedsCursor |= Array.Exists(op.Instructions, static instruction =>
            instruction.Op is WallpaperOpcode.Pointer or WallpaperOpcode.PreviousPointer);

        Span<Vector4> data = stackalloc Vector4[ShaderCompiler.DialectUniformSize / 16];
        data.Clear();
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
                data[16 + slot] = new(pixels.Width, pixels.Height, pixels.Width, pixels.Height);
                if (pixels.StoredWidth != pixels.Width || pixels.StoredHeight != pixels.Height)
                    data[20 + slot] = new(pixels.X, pixels.Y, -pixels.Width, pixels.Height);
            }
            else if (input.Width > 0)
            {
                slots[slot] = input.Slot;
                data[16 + slot] = new(input.Width, input.Height, input.Width, input.Height);
                if (input.Original) original |= bit;
                if (input.Spec.Repeat) repeat |= bit;
                if (input.Raw) raw |= bit;
            }
        }

        _uniforms ??= device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None,
            ResourceDescription.Buffer(ShaderCompiler.DialectUniformSize * WallpaperTargetPool.Capacity),
            ResourceStates.GenericRead);
        int index = _uniformCount++;
        Vector4* mapped = _uniforms.Map<Vector4>(0);
        try { data.CopyTo(new Span<Vector4>(mapped + index * data.Length, data.Length)); }
        finally { _uniforms.Unmap(0); }
        ulong address = _uniforms.GPUVirtualAddress + (ulong)index * ShaderCompiler.DialectUniformSize;
        Format format = draw.Output is { } target ? StorageFormat(target.Spec.Format) : Format.R16G16B16A16_Float;
        uint destination = draw.Output == null ? 1u : rawOutput || format != Format.R8G8B8A8_UNorm ? 2u : 0u;
        return draw with
        {
            Source = slots[0], Mask = slots[1], PhaseMap = slots[2], OpacityMap = slots[3],
            Dialect = new(address, original, repeat, raw, destination)
        };
    }

    private ID3D12PipelineState DialectPipeline(ID3D12Device device, WallpaperDialectCompiler.Program program, Format format)
    {
        _dialectPipelines ??= [];
        var key = ("WallpaperScene/dialect-v4/" + program.Key, format);
        if (_dialectPipelines.TryGetValue(key, out var state)) return state;
        _dialectRoot ??= device.CreateRootSignature(new RootSignatureDescription1(RootSignatureFlags.None,
            [new RootParameter1(new RootConstants(0, 0, ShaderCompiler.DialectRootVectors * 4), ShaderVisibility.All),
             TextureRegister(0), TextureRegister(1), TextureRegister(2), TextureRegister(3),
             new RootParameter1(RootParameterType.ConstantBufferView, new RootDescriptor1(1, 0), ShaderVisibility.Pixel)],
            [Sampler(0, TextureAddressMode.Clamp), Sampler(1, TextureAddressMode.Wrap)]));
        state = device.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
        {
            RootSignature = _dialectRoot,
            VertexShader = ShaderCompiler.Compile(ShaderCompiler.DialectVertex, "DialectVS", "vs_6_0"),
            PixelShader = program.Bytecode,
            PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
            RenderTargetFormats = [format],
            SampleDescription = new(1, 0),
            SampleMask = uint.MaxValue,
            BlendState = format == Format.R16G16B16A16_Float
                ? new BlendDescription(Blend.One, Blend.InverseSourceAlpha, Blend.One, Blend.InverseSourceAlpha)
                : BlendDescription.Opaque,
            RasterizerState = new() { CullMode = CullMode.None, FillMode = FillMode.Solid },
            DepthStencilState = new DepthStencilDescription { DepthEnable = false, StencilEnable = false }
        });
        _dialectPipelines.Add(key, state);
        return state;

        static StaticSamplerDescription Sampler(uint register, TextureAddressMode mode) =>
            new(register, Filter.MinMagMipLinear, mode, mode, mode, 0, 0, ComparisonFunction.Never,
                StaticBorderColor.TransparentBlack, 0, float.MaxValue, ShaderVisibility.Pixel, 0);
    }

    private void RecordDialect(ID3D12GraphicsCommandList commands, GpuDescriptorHandle descriptors,
        in Pass pass, DialectBinding binding, Vector4 frame, Vector4* constants)
    {
        constants[3] = new((float)(_seconds % (5 * 86400)), BitConverter.UInt32BitsToSingle(binding.Original),
            BitConverter.UInt32BitsToSingle(binding.Repeat), BitConverter.UInt32BitsToSingle(binding.Destination));
        constants[4] = new(_shaderPointer, _previousPointer.X, _previousPointer.Y);
        constants[5] = new(_size.OutputWidth, _size.OutputHeight,
            (float)_size.OutputWidth / _size.OutputHeight, _frameTime);
        constants[6] = new(BitConverter.UInt32BitsToSingle(binding.Raw), 0, 0, 0);
        constants[7] = frame;
        commands.SetGraphicsRootSignature(_dialectRoot!);
        if (pass.Output == null) commands.SetPipelineState(pass.TargetPipeline!);
        commands.SetGraphicsRoot32BitConstants(0, ShaderCompiler.DialectRootVectors * 4, constants, 0);
        commands.SetGraphicsRootDescriptorTable(1, descriptors + pass.Source * _stride);
        commands.SetGraphicsRootDescriptorTable(2, descriptors + pass.Mask * _stride);
        commands.SetGraphicsRootDescriptorTable(3, descriptors + pass.PhaseMap * _stride);
        commands.SetGraphicsRootDescriptorTable(4, descriptors + pass.OpacityMap * _stride);
        commands.SetGraphicsRootConstantBufferView(5, binding.UniformAddress);
        commands.DrawInstanced(4, 1, 0, 0);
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
        GpuGraphics.DisposeResource(_uniforms);
        GpuGraphics.DisposeResource(_dialectRoot);
        _uniforms = null;
        _dialectRoot = null;
    }
}
