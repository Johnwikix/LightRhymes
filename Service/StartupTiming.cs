using System;
using System.Diagnostics;
using System.Threading;

namespace WinExSpectrumTest.Service;

/// <summary>Release-enabled one-shot cold-start milestones with zero steady-state frame allocations.</summary>
internal static class StartupTiming
{
    private static long _processStart;
    private static long _appCtorStart;
    private static long _appCtorEnd;
    private static long _startAsyncBegin;
    private static long _settingsDirResolved;
    private static long _settingsLoaded;
    private static long _pluginWaitStart;
    private static long _pluginWaitEnd;
    private static int _pluginWaited;
    private static int _pluginTimedOut;
    private static long _restoreBegin;
    private static long _displaysStarted;
    private static long _trayReady;
    private static long _policiesStarted;
    private static long _firstWindowShown;
    private static long _restoreEnd;
    private static long _firstCanvasLoaded;
    private static long _firstGpuGraphicsBegin;
    private static long _firstGpuGraphicsEnd;
    private static long _firstSwapChainBindQueued;
    private static long _firstSwapChainBound;
    private static long _firstValidFrame;
    private static long _requestedModeReady;
    private static int _firstFrameRecorded;
    private static int _requestedModeRecorded;
    private static int _liveGpuClaimed;
    private static int _summaryEmitted;
    private static string? _firstFrameHost;
    private static string? _firstFrameEffect;

    internal static void MarkProcessStart() => Latch(ref _processStart);
    internal static void MarkAppCtorStart() => Latch(ref _appCtorStart);
    internal static void MarkAppCtorEnd() => Latch(ref _appCtorEnd);
    internal static void MarkStartAsyncBegin() => Latch(ref _startAsyncBegin);
    internal static void MarkSettingsDirResolved() => Latch(ref _settingsDirResolved);
    internal static void MarkSettingsLoaded() => Latch(ref _settingsLoaded);
    internal static void MarkPluginWaitStart() => Latch(ref _pluginWaitStart);

    internal static void MarkPluginWaitEnd(bool waited, bool timedOut)
    {
        if (waited) Volatile.Write(ref _pluginWaited, 1);
        if (timedOut) Volatile.Write(ref _pluginTimedOut, 1);
        Latch(ref _pluginWaitEnd);
    }

    internal static void MarkRestoreBegin() => Latch(ref _restoreBegin);
    internal static void MarkDisplaysStarted() => Latch(ref _displaysStarted);
    internal static void MarkTrayReady() => Latch(ref _trayReady);
    internal static void MarkPoliciesStarted() => Latch(ref _policiesStarted);
    internal static void MarkFirstWindowShown() => Latch(ref _firstWindowShown);

    internal static void MarkRestoreEnd()
    {
        Latch(ref _restoreEnd);
        TryEmitSummary(force: false);
    }

    internal static void MarkFirstCanvasLoaded() => Latch(ref _firstCanvasLoaded);

    /// <summary>Claims startup timing ownership for the first live GpuGraphics instance (excludes warmup).</summary>
    internal static bool TryClaimFirstLiveGpuGraphics() => Interlocked.Exchange(ref _liveGpuClaimed, 1) == 0;

    internal static void MarkFirstGpuGraphicsBegin() => Latch(ref _firstGpuGraphicsBegin);
    internal static void MarkFirstGpuGraphicsEnd() => Latch(ref _firstGpuGraphicsEnd);
    internal static void MarkFirstSwapChainBindQueued() => Latch(ref _firstSwapChainBindQueued);
    internal static void MarkFirstSwapChainBound() => Latch(ref _firstSwapChainBound);

    internal static void MarkFirstValidFrame(string host, string? effectId, bool requestedModeReady)
    {
        if (Volatile.Read(ref _firstFrameRecorded) != 0)
        {
            if (requestedModeReady && Volatile.Read(ref _requestedModeRecorded) == 0)
                MarkRequestedModeReady();
            return;
        }
        if (Interlocked.Exchange(ref _firstFrameRecorded, 1) == 0)
        {
            _firstFrameHost = host;
            _firstFrameEffect = effectId;
            Latch(ref _firstValidFrame);
            if (requestedModeReady) MarkRequestedModeReady();
            TryEmitSummary(force: false);
        }
    }

    internal static void MarkRequestedModeReady()
    {
        if (Volatile.Read(ref _requestedModeRecorded) != 0) return;
        if (Interlocked.Exchange(ref _requestedModeRecorded, 1) == 0)
            Latch(ref _requestedModeReady);
    }

    internal static void FlushIfPending() => TryEmitSummary(force: true);

    private static void Latch(ref long target)
    {
        if (Volatile.Read(ref target) != 0) return;
        long now = Stopwatch.GetTimestamp();
        Interlocked.CompareExchange(ref target, now, 0);
    }

    private static void TryEmitSummary(bool force)
    {
        if (Volatile.Read(ref _summaryEmitted) != 0) return;
        if (!force && (Volatile.Read(ref _restoreEnd) == 0 || Volatile.Read(ref _firstValidFrame) == 0)) return;
        if (Interlocked.Exchange(ref _summaryEmitted, 1) != 0) return;

        long origin = Volatile.Read(ref _processStart);
        if (origin == 0) origin = Volatile.Read(ref _appCtorStart);
        if (origin == 0) return;

        string Ms(long stamp) => stamp == 0
            ? "n/a"
            : FormattableString.Invariant($"{Stopwatch.GetElapsedTime(origin, stamp).TotalMilliseconds:F1}ms");

        string Span(long start, long end) => start == 0 || end == 0
            ? "n/a"
            : FormattableString.Invariant($"{Stopwatch.GetElapsedTime(start, end).TotalMilliseconds:F1}ms");

        bool pluginWaited = Volatile.Read(ref _pluginWaited) != 0;
        bool pluginTimedOut = Volatile.Read(ref _pluginTimedOut) != 0;
        string host = _firstFrameHost ?? "none";
        string effect = _firstFrameEffect ?? "none";

        AppLog.Info(FormattableString.Invariant(
            $"Startup timing ({(force ? "partial" : "ready")}): host={host}, effect={effect}, appCtor={Ms(_appCtorStart)}->{Ms(_appCtorEnd)}, startAsync={Ms(_startAsyncBegin)}, settingsDir={Ms(_settingsDirResolved)}, settingsLoaded={Ms(_settingsLoaded)}, pluginWait={(pluginWaited ? Span(_pluginWaitStart, _pluginWaitEnd) : "skipped")}{(pluginTimedOut ? "(timeout)" : "")}, restore={Ms(_restoreBegin)}->{Ms(_restoreEnd)} (displays={Ms(_displaysStarted)}, tray={Ms(_trayReady)}, policies={Ms(_policiesStarted)}, firstShow={Ms(_firstWindowShown)}), firstCanvasLoaded={Ms(_firstCanvasLoaded)}, gpuInit={Span(_firstGpuGraphicsBegin, _firstGpuGraphicsEnd)}, swapChainBind={Ms(_firstSwapChainBindQueued)}->{Ms(_firstSwapChainBound)}, firstValidFrame={Ms(_firstValidFrame)}, requestedModeReady={Ms(_requestedModeReady)}."));
    }
}
