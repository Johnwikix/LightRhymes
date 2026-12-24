using System;
using System.Collections.Generic;
using System.Threading;
using WinExSpectrumTest.Model;
using WinExSpectrumTest.Service;
using WinExSpectrumTest.Service.FoliaPlugins;

namespace WinExSpectrumTest.Effects.Folia.Scripting;

/// <summary>Exclusively owns a prepared QuickJS session and its runtime resources. Never stored in FoliaModePlan.</summary>
internal sealed class FoliaPluginScene : IDisposable
{
    private FoliaScriptSession? _session;
    private readonly List<FoliaPluginDecodedTexture> _textureLeases = [];
    private int _disposed;

    internal FoliaPluginDefinition Plugin { get; }
    internal FoliaPluginParameterSnapshot PrepareParameters { get; }
    internal FoliaLineHandoff? Handoff { get; }
    internal long ActivationId { get; }
    internal string ProbeActivationKey { get; }
    internal bool GpuProbePromoted { get; set; }
    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    internal FoliaScriptSession? Session => Volatile.Read(ref _session);

    internal FoliaPluginScene(
        FoliaScriptSession session,
        FoliaPluginDefinition plugin,
        FoliaPluginParameterSnapshot prepareParameters,
        FoliaLineHandoff? handoff,
        long activationId,
        string probeActivationKey)
    {
        _session = session;
        Plugin = plugin;
        PrepareParameters = prepareParameters;
        Handoff = handoff;
        ActivationId = activationId;
        ProbeActivationKey = probeActivationKey;
        foreach (var tex in plugin.Textures)
        {
            if (tex.Decoded is { } decoded)
                _textureLeases.Add(decoded.Retain());
        }
    }

    internal bool TryEndProbeCleanly()
    {
        if (string.IsNullOrEmpty(ProbeActivationKey)) return false;
        FoliaModePluginService.Shared.Probes.EndActivationCleanly(ProbeActivationKey);
        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var session = Interlocked.Exchange(ref _session, null);
        if (session is not null)
        {
            try { session.Dispose(); }
            catch (Exception ex) { AppLog.Caught(ex, "Disposing FoliaPluginScene session"); }
        }
        foreach (var lease in _textureLeases)
        {
            try { lease.Dispose(); }
            catch (Exception ex) { AppLog.Caught(ex, "Releasing FoliaPluginScene texture lease"); }
        }
        _textureLeases.Clear();
    }
}
