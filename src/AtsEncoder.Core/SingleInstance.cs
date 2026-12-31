using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace AtsEncoder.Core;

/// <summary>What a launch asks for: from the command line, the right-click menu or a second instance.</summary>
public sealed record LaunchRequest(List<string> Paths, string? Quality, bool SizeLimit, bool Start)
{
    /// <summary>Parses: [--paths-file F] [--path P]... [P...] [--quality max|high|balanced|smallest] [--size-limit] [--start]</summary>
    public static LaunchRequest Parse(IReadOnlyList<string> args)
    {
        var paths = new List<string>();
        string? quality = null;
        bool size = false, start = false;
        for (int i = 0; i < args.Count; i++)
        {
            var a = args[i];
            switch (a.ToLowerInvariant())
            {
                case "--paths-file" when i + 1 < args.Count:
                    var file = args[++i];
                    try
                    {
                        paths.AddRange(File.ReadAllLines(file, Encoding.UTF8).Where(l => !string.IsNullOrWhiteSpace(l)));
                        File.Delete(file);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write($"Could not read {file}: {e.Message}"); }
                    break;
                case "--path" when i + 1 < args.Count: paths.Add(args[++i]); break;
                case "--quality" when i + 1 < args.Count: quality = args[++i]; break;
                case "--size-limit": size = true; break;
                case "--start": start = true; break;
                default: if (!a.StartsWith("--", StringComparison.Ordinal)) paths.Add(a); break;
            }
        }
        return new LaunchRequest(paths, quality, size, start);
    }

    public bool IsEmpty => Paths.Count == 0;
}

/// <summary>Mutex Local\ATSEncoder.Instance plus a named pipe per user,
/// so selecting 10 files makes one queue and one window.</summary>
public sealed class SingleInstance : IDisposable
{
    const string MutexName = @"Local\ATSEncoder.Instance";
    readonly Mutex _mutex;
    readonly CancellationTokenSource _stop = new();
    public bool IsFirst { get; }

    static string PipeName => "ATSEncoder." + (WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName);

    public SingleInstance()
    {
        _mutex = new Mutex(true, MutexName, out bool created);
        IsFirst = created;
    }

    /// <summary>Second instance: hands the request to the first and returns true if it was delivered.</summary>
    public static bool SendToFirst(LaunchRequest request, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                pipe.Connect(Math.Max(100, (int)(deadline - Environment.TickCount64)));
                var bytes = JsonSerializer.SerializeToUtf8Bytes(request, JsonFile.Options);
                pipe.Write(bytes);
                pipe.Flush();
                return true;
            }
            catch (TimeoutException) { }
            catch (IOException) { Thread.Sleep(50); } // the first instance is between connections
        }
        return false;
    }

    /// <summary>First instance: listens for requests from later launches until disposed.</summary>
    public void Listen(Action<LaunchRequest> onRequest)
    {
        _ = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(PipeName, PipeDirection.In,
                        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                    using var ms = new MemoryStream();
                    await server.CopyToAsync(ms, _stop.Token).ConfigureAwait(false);
                    var req = JsonSerializer.Deserialize<LaunchRequest>(ms.ToArray(), JsonFile.Options);
                    if (req is not null) onRequest(req);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception e) when (e is IOException or JsonException) { Log.Write($"Pipe: {e.Message}"); }
            }
        });
    }

    public void Dispose()
    {
        _stop.Cancel();
        if (IsFirst) { try { _mutex.ReleaseMutex(); } catch (ApplicationException) { } }
        _mutex.Dispose();
    }
}
