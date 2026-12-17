using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Arena.LagProxy;

/// <summary>
/// A Windows high-resolution waitable timer (Windows 10 1803 and later),
/// usable with <see cref="WaitHandle.WaitAny(WaitHandle[])"/>. It wakes within
/// about a millisecond without changing the whole system's timer rate.
/// Returns null elsewhere, and callers fall back to a normal wait.
/// </summary>
internal sealed class PreciseTimer : WaitHandle
{
    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint TimerAllAccess = 0x001F0003;

    private PreciseTimer(SafeWaitHandle handle)
    {
        SafeWaitHandle = handle;
    }

    public static PreciseTimer? TryCreate()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var handle = CreateWaitableTimerExW(IntPtr.Zero, null, CreateWaitableTimerHighResolution, TimerAllAccess);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }

        return new PreciseTimer(handle);
    }

    /// <summary>Signals once, after <paramref name="delay"/>.</summary>
    public void Arm(TimeSpan delay)
    {
        // Negative means "relative to now", in 100-nanosecond units.
        long dueTime = -Math.Max(1, delay.Ticks);
        SetWaitableTimer(SafeWaitHandle, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false);
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(IntPtr attributes, string? name, uint flags, uint access);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long dueTime, int period,
        IntPtr completionRoutine, IntPtr completionArg, [MarshalAs(UnmanagedType.Bool)] bool resume);
}
