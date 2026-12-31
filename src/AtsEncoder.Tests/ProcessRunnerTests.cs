using System.Diagnostics;
using AtsEncoder.Core;

namespace AtsEncoder.Tests;

public sealed class ProcessRunnerTests
{
    static string System32(string exe) => Path.Combine(Environment.SystemDirectory, exe);

    /// <summary>Waiting for output must not use up the thread pool: timers, chunk recording and pausing all need it.</summary>
    [Fact]
    public async Task RunningProcessesLeaveTheThreadPoolFree()
    {
        // A busy processor, as while ffmpeg runs: .NET then doesn't add threads to a blocked pool.
        using var stop = new CancellationTokenSource();
        for (int i = 0; i < Environment.ProcessorCount; i++)
            new Thread(() => { while (!stop.IsCancellationRequested) { } }) { IsBackground = true, Priority = ThreadPriority.BelowNormal }.Start();
        await Task.Delay(1500); // .NET samples the load twice a second

        // Quiet processes (about 5 s each), enough to block every pool thread if reading their output did.
        var runs = Enumerable.Range(0, Environment.ProcessorCount * 2).Select(_ => ProcessRunner.RunAsync(
            System32("cmd.exe"), ["/c", "ping -n 6 127.0.0.1 >nul"], RunPriority.Normal, null, null, default)).ToArray();

        var ran = new ManualResetEventSlim();
        long worst = 0;
        // Measured on a thread of its own, which a blocked pool can't delay.
        var measured = new TaskCompletionSource();
        new Thread(() =>
        {
            for (int i = 0; i < 10; i++)
            {
                Thread.Sleep(100);
                ran.Reset();
                var sw = Stopwatch.StartNew();
                ThreadPool.UnsafeQueueUserWorkItem(_ => ran.Set(), null);
                ran.Wait(3000);
                worst = Math.Max(worst, sw.ElapsedMilliseconds);
            }
            measured.SetResult();
        }) { IsBackground = true }.Start();
        await measured.Task;
        stop.Cancel();
        await Task.WhenAll(runs);

        Assert.True(worst < 2000, $"the thread pool was blocked for {worst} ms");
    }

    [Fact]
    public async Task ReadsAllOutputAndKeepsTheLastErrors()
    {
        var output = new List<string>();
        var r = await ProcessRunner.RunAsync(System32("cmd.exe"), ["/c", "(for /L %i in (1,1,200) do @echo out %i) & (for /L %i in (1,1,60) do @echo err %i 1>&2) & exit 3"],
            RunPriority.Normal, output.Add, null, default);
        Assert.Equal(3, r.ExitCode);
        Assert.Equal(200, output.Count);
        Assert.Equal("out 200", output[^1].Trim());
        Assert.Equal(50, r.StderrTail.Count);
        Assert.Equal("err 60", r.LastError);
    }
}
