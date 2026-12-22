using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Arena.LoadTest;

/// <summary>
/// Processor time a program has used, in seconds. Windows' usual counter
/// checks who is running 64 times a second, and mostly misses game servers
/// that work for a fraction of a millisecond at a time. Its cycle counter
/// doesn't. On Linux, the usual one is exact.
/// </summary>
public static class CpuTime
{
    private static readonly double CyclesPerSecond = OperatingSystem.IsWindows() ? MeasureCyclesPerSecond() : 0;

    public static double SecondsUsedBy(Process process)
    {
        if (OperatingSystem.IsWindows() && QueryProcessCycleTime(process.Handle, out ulong cycles))
            return cycles / CyclesPerSecond;
        process.Refresh();
        return process.TotalProcessorTime.TotalSeconds;
    }

    /// <summary>Keeps this thread busy for a moment and sees how many cycles that took. The best of a few tries is the least interrupted.</summary>
    private static double MeasureCyclesPerSecond()
    {
        double best = 0;
        for (int i = 0; i < 5; i++)
        {
            var clock = Stopwatch.StartNew();
            QueryThreadCycleTime(GetCurrentThread(), out ulong before);
            while (clock.ElapsedMilliseconds < 50) { }
            QueryThreadCycleTime(GetCurrentThread(), out ulong after);
            best = Math.Max(best, (after - before) / clock.Elapsed.TotalSeconds);
        }
        return best;
    }

    [DllImport("kernel32.dll")] private static extern bool QueryProcessCycleTime(IntPtr process, out ulong cycles);
    [DllImport("kernel32.dll")] private static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
}
