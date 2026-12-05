using System.Diagnostics;
using System.Runtime.InteropServices;

// Windows process counters: I/O transfers include cached reads and pipes, not physical disk I/O.
internal sealed class Resources : IDisposable
{
    private readonly object gate = new();
    private readonly Process own = Process.GetCurrentProcess();
    private readonly Dictionary<int, Process> children = [];
    private readonly Timer timer;
    private readonly Counters initial;
    private Counters childTotals;
    private ulong childPeakWorkingSet, observedCombinedPrivate;
    private bool disposed;
    internal Resources() { initial = Read(own); Sample(); timer = new Timer(_ => Sample(), null, 5, 5); }
    internal void Child(Process process, string phase)
    {
        lock (gate)
        {
            if (phase == "start") children.Add(process.Id, process);
            SampleLocked();
            if (phase == "end")
            {
                var final = Read(process);
                childTotals = childTotals.Add(final);
                childPeakWorkingSet = Math.Max(childPeakWorkingSet, final.PeakWorkingSet);
                children.Remove(process.Id);
            }
        }
    }
    internal Snapshot Finish()
    {
        lock (gate)
        {
            SampleLocked(); var final = Read(own);
            return new((final.Cpu100ns - initial.Cpu100ns) / 10000.0, childTotals.Cpu100ns / 10000.0,
                final.ReadBytes - initial.ReadBytes, final.WriteBytes - initial.WriteBytes,
                childTotals.ReadBytes, childTotals.WriteBytes, final.PeakWorkingSet, childPeakWorkingSet, observedCombinedPrivate);
        }
    }
    private void Sample() { lock (gate) { if (!disposed) SampleLocked(); } }
    private void SampleLocked()
    {
        var total = Read(own).Private;
        foreach (var child in children.Values) total += Read(child).Private;
        observedCombinedPrivate = Math.Max(observedCombinedPrivate, total);
    }
    private static Counters Read(Process process)
    {
        var handle = process.Handle;
        if (!GetProcessMemoryInfo(handle, out var memory, (uint)Marshal.SizeOf<Memory>())
            || !GetProcessIoCounters(handle, out var io)
            || !GetProcessTimes(handle, out _, out _, out var kernel, out var user)) throw new System.ComponentModel.Win32Exception();
        return new(memory.PrivateUsage, memory.PeakWorkingSetSize, kernel + user, io.ReadTransferCount, io.WriteTransferCount);
    }
    internal sealed record Snapshot(double OwnCpuMs, double ChildCpuMs, ulong OwnReadBytes, ulong OwnWriteBytes,
        ulong ChildReadBytes, ulong ChildWriteBytes, ulong OwnPeakWorkingSet, ulong ChildPeakWorkingSet, ulong ObservedCombinedPrivate);
    private readonly record struct Counters(ulong Private, ulong PeakWorkingSet, ulong Cpu100ns, ulong ReadBytes, ulong WriteBytes)
    {
        internal Counters Add(Counters other) => new(0, Math.Max(PeakWorkingSet, other.PeakWorkingSet), Cpu100ns + other.Cpu100ns, ReadBytes + other.ReadBytes, WriteBytes + other.WriteBytes);
    }
    [StructLayout(LayoutKind.Sequential)] private struct Memory
    {
        public uint Size, PageFaults;
        public ulong PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Io
    { public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }
    [DllImport("psapi.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(nint process, out Memory counters, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(nint process, out Io counters);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(nint process, out ulong created, out ulong exited, out ulong kernel, out ulong user);
    public void Dispose()
    {
        timer.Dispose();
        // A queued callback either finishes under gate first or observes disposed afterwards.
        lock (gate) { disposed = true; own.Dispose(); }
    }
}
