using System.Text;

namespace AtsEncoder.Core;

/// <summary>Local log for support: logs\ats-YYYYMMDD.log, the last 14 kept. Nothing is sent anywhere.</summary>
public static class Log
{
    static readonly object Gate = new();
    static bool _headerWritten;
    public static string? Header { get; set; }

    public static string CurrentFile => Path.Combine(AppPaths.Logs, $"ats-{DateTime.Now:yyyyMMdd}.log");

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppPaths.Logs);
                var sb = new StringBuilder();
                if (!_headerWritten && Header is not null)
                {
                    sb.Append(Stamp()).Append(Header).AppendLine();
                    _headerWritten = true;
                }
                foreach (var line in message.Replace("\r", "").Split('\n'))
                    sb.Append(Stamp()).Append(line).AppendLine();
                File.AppendAllText(CurrentFile, sb.ToString(), new UTF8Encoding(false));
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    static string Stamp() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ");

    /// <summary>Deletes log files beyond the newest 14.</summary>
    public static void Prune(int keep = 14)
    {
        try
        {
            if (!Directory.Exists(AppPaths.Logs)) return;
            foreach (var f in Directory.GetFiles(AppPaths.Logs, "ats-*.log").OrderByDescending(f => f, StringComparer.Ordinal).Skip(keep))
                File.Delete(f);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Formats an argument list for the log, quoting items with spaces.</summary>
    public static string Args(IEnumerable<string> args) =>
        string.Join(' ', args.Select(a => a.Length == 0 || a.Contains(' ') || a.Contains('"') ? "\"" + a.Replace("\"", "\\\"") + "\"" : a));
}
