using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AtsEncoder.Core;

public sealed record ProcessResult(int ExitCode, IReadOnlyList<string> StderrTail)
{
    /// <summary>The last stderr line that says something, for the row's details.</summary>
    public string LastError => StderrTail.LastOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? $"exit code {ExitCode}";
}

public enum RunPriority { BelowNormal, Idle, Normal }

/// <summary>Starts ffmpeg and ffprobe: no window, lowered priority, arguments as a list,
/// inside a job object so they stop when the app does, and cancel by "q" then kill.</summary>
public static class ProcessRunner
{
    public static async Task<ProcessResult> RunAsync(string exe, IEnumerable<string> args, RunPriority priority,
        Action<string>? onStdout, Action<string>? onStderr, CancellationToken ct, int tailLines = 50, Func<TimeSpan>? stopGrace = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        ct.ThrowIfCancellationRequested();
        using var p = new Process { StartInfo = psi };
        var tail = new Queue<string>();
        var stdoutDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderrDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        p.Start();
        KillOnCloseJob.Assign(p);
        try
        {
            p.PriorityClass = priority switch
            {
                RunPriority.Idle => ProcessPriorityClass.Idle,
                RunPriority.Normal => ProcessPriorityClass.Normal,
                _ => ProcessPriorityClass.BelowNormal,
            };
        }
        catch (InvalidOperationException) { } // already exited
        catch (System.ComponentModel.Win32Exception) { }
        ReadLines(p.StandardOutput, line => onStdout?.Invoke(line), stdoutDone);
        ReadLines(p.StandardError, line =>
        {
            lock (tail) { tail.Enqueue(line); while (tail.Count > tailLines) tail.Dequeue(); }
            onStderr?.Invoke(line);
        }, stderrDone);

        using (ct.Register(() => _ = StopAsync(p, stopGrace?.Invoke() ?? DefaultStopGrace)))
        {
            await p.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await Task.WhenAll(stdoutDone.Task, stderrDone.Task).WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { }).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
        lock (tail) return new ProcessResult(p.ExitCode, tail.ToArray());
    }

    /// <summary>Reads lines on a thread of its own. Not BeginOutputReadLine: on Windows each of those reads can block a
    /// thread-pool thread for as long as the process runs, so on a 4-core computer ffmpeg and one ffprobe stop every
    /// timer and continuation in the app (chunks weren't recorded, and a pause waited until ffmpeg had finished).</summary>
    static void ReadLines(StreamReader reader, Action<string> onLine, TaskCompletionSource done) =>
        new Thread(() =>
        {
            try { while (reader.ReadLine() is { } line) onLine(line); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { } // the process was disposed
            finally { done.TrySetResult(); }
        }) { IsBackground = true, Name = "Process output" }.Start();

    static readonly TimeSpan DefaultStopGrace = TimeSpan.FromSeconds(2);

    /// <summary>Asks ffmpeg to stop with "q", then kills the process tree if it hasn't exited after <paramref name="grace"/>.</summary>
    static async Task StopAsync(Process p, TimeSpan grace)
    {
        try
        {
            if (p.HasExited) return;
            await p.StandardInput.WriteAsync("q").ConfigureAwait(false);
            await p.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException) { }
        try
        {
            using var wait = new CancellationTokenSource(grace);
            await p.WaitForExitAsync(wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        catch (InvalidOperationException) { }
    }
}

/// <summary>One Windows job object for the app with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE: if the app crashes, Windows stops ffmpeg too.</summary>
static class KillOnCloseJob
{
    static readonly IntPtr Handle = Create();

    public static void Assign(Process p)
    {
        if (Handle == IntPtr.Zero) return;
        try { AssignProcessToJobObject(Handle, p.Handle); } catch (InvalidOperationException) { }
    }

    static IntPtr Create()
    {
        var h = CreateJobObject(IntPtr.Zero, null);
        if (h == IntPtr.Zero) return h;
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            SetInformationJobObject(h, 9 /* JobObjectExtendedLimitInformation */, ptr, (uint)size);
        }
        finally { Marshal.FreeHGlobal(ptr); }
        return h;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IO_COUNTERS { public ulong a, b, c, d, e, f; }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr attrs, string? name);
    [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int cls, IntPtr info, uint len);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
