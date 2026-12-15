using Microsoft.Win32.SafeHandles;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace WinExSpectrumTest.Rendering;

/// <summary>Waits on absolute frame deadlines without rounding each 120 Hz frame to whole milliseconds.</summary>
internal sealed class GpuFramePacer : IDisposable
{
    private readonly TimerHandle _timer;
    private readonly WaitHandle[] _waits;
    private double _deadline;
    private double _rate;

    internal GpuFramePacer(WaitHandle wake)
    {
        var handle = CreateWaitableTimerExW(0, 0, 2, 0x001F0003);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        _timer = new TimerHandle(handle);
        _waits = [wake, _timer];
        Reset();
    }

    internal void Reset() => _deadline = Stopwatch.GetTimestamp();

    // Establish the output clock before rendering so the first group after a
    // limit change includes rendering and swap-chain waits in its budget.
    internal void BeginFrame(double framesPerSecond)
    {
        if (framesPerSecond != 0 && (!double.IsFinite(framesPerSecond) || framesPerSecond < 1)) framesPerSecond = 60;
        if (framesPerSecond != _rate)
        {
            _rate = framesPerSecond;
            Reset();
        }
    }

    internal double OutputDeadline(int outputs) =>
        _rate == 0 ? _deadline : _deadline + outputs * (double)Stopwatch.Frequency / _rate;

    // Anchor every subframe to G1, never to the previous wait's completion.
    // Reserve the time G1 took for rendering the next group. When that exceeds
    // one output period, spread the remaining slots up to the group deadline.
    internal double NextOutputDeadline(int multiplier, int submitted, long first)
    {
        if (_rate == 0) return first;
        double remaining = Math.Max(0, OutputDeadline(multiplier) - first);
        return first + submitted * Math.Min(Stopwatch.Frequency / _rate, remaining / (multiplier - 1));
    }

    internal void Wait(double framesPerSecond, long rebuildDeadline = long.MaxValue, int submitted = 1)
    {
        BeginFrame(framesPerSecond);
        if (_rate == 0)
        {
            Reset();
            return;
        }
        // Zero submissions still consume one slot, avoiding busy polling.
        _deadline = OutputDeadline(Math.Max(1, submitted));
        double deadline = Math.Min(_deadline, rebuildDeadline);
        if (deadline <= Stopwatch.GetTimestamp() || !WaitUntil(deadline) || deadline < _deadline) Reset();
    }

    // Independent of the real-frame deadline. A settings change wakes both waits.
    internal bool WaitUntil(double deadline)
    {
        double remaining = deadline - Stopwatch.GetTimestamp();
        if (remaining <= 0)
        {
            return true;
        }
        long due = -Math.Max(1, (long)(remaining * 10_000_000 / Stopwatch.Frequency));
        if (!SetWaitableTimer(_timer.SafeWaitHandle, in due, 0, 0, 0, false))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return WaitHandle.WaitAny(_waits) != 0;
    }

    public void Dispose() => _timer.Dispose();

    private sealed class TimerHandle : WaitHandle
    {
        internal TimerHandle(SafeWaitHandle handle) => SafeWaitHandle = handle;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes, nint name, uint flags, uint access);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, in long dueTime, int period, nint completion, nint argument,
        [MarshalAs(UnmanagedType.Bool)] bool resume);
}
