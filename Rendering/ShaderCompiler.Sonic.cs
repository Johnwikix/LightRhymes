using System;
using System.IO;
using System.Threading;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D12.Shader;
using WinExSpectrumTest.Effects.Sonic.Community;
using WinExSpectrumTest.Service.SonicModes;

namespace WinExSpectrumTest.Rendering;

internal static partial class ShaderCompiler
{
    internal static byte[] CompileSonic(SonicPackage package, SonicPass pass, string profile, bool temporal, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!SonicModeService.Shared.Current.IsAuthorized(package)) throw new OperationCanceledException();
        string entry = profile switch { "cs_5_0" => "SonicCS", "vs_5_0" => "SonicVS", _ => "SonicPS" };
        string footer = pass.Kind switch
        {
            "compute" => SonicShaderApi.Compute,
            "fullscreen" => SonicShaderApi.Fullscreen,
            _ => SonicShaderApi.Mesh + "\n" + (temporal ? SonicShaderApi.TemporalPixel : SonicShaderApi.Pixel)
        };
        string source = (pass.Stage == "overlay" ? "#define SONIC_OVERLAY 1\n" : "#define SONIC_OVERLAY 0\n")
            + SonicShaderApi.Header + "\n#line 1 \"" + pass.File + "\"\n" + package.Sources[pass.File]
            + "\n#line 1 \"SonicHost\"\n" + footer;
        // Cache only host-compiled bytes in the bounded plugin LRU. Never trust a package's bytecode.
        string key = Key(source, entry, profile);
        byte[]? bytes = null;
        lock (PluginCacheGate)
        {
            if (PluginMemCache.TryGetValue(key, out var item))
            {
                PluginMemLru.Remove(item);
                PluginMemLru.AddFirst(item);
                bytes = item.Value.Bytes;
            }
        }
        bool hit = bytes != null;
        if (!hit)
        {
            try { bytes = CompileNative(source, entry, profile); }
            catch (Exception ex)
            {
                throw new InvalidDataException($"{pass.File} ({profile}) {ex.Message[..Math.Min(2048, ex.Message.Length)]}", ex);
            }
        }
        token.ThrowIfCancellationRequested();
        // The same file may be reused with a different set of inputs. Check each use even on a hit.
        using var shader = Compiler.Reflect<ID3D12ShaderReflection>(bytes!)
            ?? throw new InvalidDataException($"Cannot inspect {pass.File}.");
        if (entry == "SonicCS")
        {
            shader.GetThreadGroupSize(out var x, out var y, out var z);
            if (x != 8 || y != 8 || z != 1) throw new InvalidDataException("Invalid compute group.");
        }
        var desc = shader.Description;
        for (uint i = 0; i < desc.BoundResources; i++)
        {
            var r = shader.GetResourceBindingDescription(i);
            bool texture = r.Dimension == ShaderResourceViewDimension.Texture2D && r.ReturnType == ResourceReturnType.Float;
            bool allowed = r.Type switch
            {
                ShaderInputType.ConstantBuffer => (r.BindPoint == 0 && r.Name == "SonicFrame")
                    || (r.BindPoint == 1 && r.Name == "SonicAudio"),
                ShaderInputType.Sampler => r.BindPoint <= 2,
                ShaderInputType.Texture => texture && r.BindPoint switch
                {
                    0 => pass.Color,
                    1 => pass.Depth,
                    _ => r.BindPoint - 2 < pass.Reads.Length
                },
                ShaderInputType.UnorderedAccessViewRWTyped => texture && entry == "SonicCS" && r.BindPoint == 0 && r.Name == "sonicOutput",
                _ => false
            };
            if (!allowed || r.BindCount != 1)
                throw new InvalidDataException($"{pass.File}: undeclared or invalid resource {r.Name}.");
        }
        if (!hit) StorePluginMem(key, bytes!);
        return bytes!;
    }
}
