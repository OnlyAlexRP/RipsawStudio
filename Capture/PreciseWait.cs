using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RipsawStudio.Capture;

/// <summary>
/// Waits for an event or a sub-millisecond deadline, whichever comes first. A plain
/// WaitOne(ms) rounds up to the system tick (15.6 ms unless something raised the timer
/// resolution), far too coarse to space generated frames a few milliseconds apart.
/// </summary>
internal sealed class PreciseWait : IDisposable
{
    /// <summary>A kernel handle this object owns and closes, waitable with WaitAny.</summary>
    internal sealed class KernelHandle : WaitHandle
    {
        public KernelHandle(IntPtr handle) => SafeWaitHandle = new SafeWaitHandle(handle, ownsHandle: true);
    }

    private readonly KernelHandle? _timer;

    public PreciseWait()
    {
        // High resolution timers exist from Windows 10 1803; older ones fall back to WaitOne.
        IntPtr h = CreateWaitableTimerExW(IntPtr.Zero, null, CreateWaitableTimerHighResolution, TimerAllAccess);
        if (h != IntPtr.Zero) _timer = new KernelHandle(h);
    }

    /// <summary>Returns when <paramref name="wake"/> is set or <paramref name="ticks"/> (100 ns) have passed.</summary>
    public void Wait(WaitHandle wake, long ticks) => Wait(new[] { wake }, ticks);

    /// <summary>
    /// Returns when any of <paramref name="wake"/> is set or <paramref name="ticks"/> (100 ns) have
    /// passed: the index of the handle that ended the wait, or -1 on time. With no time left it
    /// only checks the handles. A handle that is returned has been acquired (an auto-reset event
    /// is reset, a semaphore counted down); the others are left as they were.
    /// </summary>
    public int Wait(WaitHandle[] wake, long ticks)
    {
        if (ticks <= 0) return Index(WaitHandle.WaitAny(wake, 0));
        if (_timer is null) return Index(WaitHandle.WaitAny(wake, (int)Math.Max(1, ticks / 10_000)));
        long due = -ticks;   // negative: relative to now
        if (!SetWaitableTimer(_timer.SafeWaitHandle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
            return Index(WaitHandle.WaitAny(wake, (int)Math.Max(1, ticks / 10_000)));
        int i = WaitHandle.WaitAny([.. wake, _timer]);
        return i == wake.Length ? -1 : i;
    }

    private static int Index(int i) => i == WaitHandle.WaitTimeout ? -1 : i;

    public void Dispose() => _timer?.Dispose();

    private const uint CreateWaitableTimerHighResolution = 0x2, TimerAllAccess = 0x1F0003;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, string? name, uint flags, uint access);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long dueTime, int period,
                                                IntPtr completion, IntPtr arg, bool resume);
}
