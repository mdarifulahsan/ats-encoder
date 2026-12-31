using System.ComponentModel;
using System.Runtime.InteropServices;

namespace AtsEncoder.Core;

/// <summary>What happens when the queue ends. Never saved: it goes back to
/// <see cref="Nothing"/> when the app restarts.</summary>
public enum FinishAction { Nothing, Quit, Sleep, Hibernate, ShutDown }

public static class FinishActions
{
    /// <summary>Seconds of countdown, with a Cancel button, before the action runs.</summary>
    public const int CountdownSeconds = 60;

    public static string DisplayName(this FinishAction a) => a switch
    {
        FinishAction.Nothing => "Do nothing",
        FinishAction.Quit => "Quit ATS Encoder",
        FinishAction.Sleep => "Sleep",
        FinishAction.Hibernate => "Hibernate",
        FinishAction.ShutDown => "Shut down",
        _ => a.ToString(),
    };

    /// <summary>The button that runs it straight away, in the countdown.</summary>
    public static string NowLabel(this FinishAction a) => a switch
    {
        FinishAction.Quit => "Quit now",
        FinishAction.Sleep => "Sleep now",
        FinishAction.Hibernate => "Hibernate now",
        FinishAction.ShutDown => "Shut down now",
        _ => "OK",
    };

    /// <summary>"The computer will shut down in 42 seconds."</summary>
    public static string CountdownText(this FinishAction a, int seconds)
    {
        var s = seconds == 1 ? "1 second" : $"{seconds} seconds";
        return a switch
        {
            FinishAction.Quit => $"ATS Encoder will close in {s}.",
            FinishAction.Sleep => $"The computer will go to sleep in {s}.",
            FinishAction.Hibernate => $"The computer will hibernate in {s}.",
            FinishAction.ShutDown => $"The computer will shut down in {s}. Programs with unsaved work can still ask to save it.",
            _ => "",
        };
    }

    /// <summary>The action runs once, after the whole queue, even if some files failed. Not after Cancel, and not
    /// after a pause: the queue isn't finished then.</summary>
    public static bool ShouldRun(FinishAction a, QueueSummary s) => a != FinishAction.Nothing && !s.WasCancelled && s.Paused == 0;

    /// <summary>The choices offered: Hibernate only if this computer allows it.</summary>
    public static IReadOnlyList<FinishAction> Available() =>
        Enum.GetValues<FinishAction>().Where(a => a != FinishAction.Hibernate || HibernateAllowed()).ToList();

    public static bool HibernateAllowed()
    {
        try { return IsPwrHibernateAllowed(); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    /// <summary>Sleep, hibernate or shut down. Quit is the app's own job. Returns false (and logs why) if Windows refused.</summary>
    public static bool RunSystemAction(FinishAction a)
    {
        Log.Write($"When finished: {a.DisplayName()}");
        bool ok = a switch
        {
            FinishAction.Sleep => SetSuspendState(false, false, false),
            FinishAction.Hibernate => SetSuspendState(true, false, false),
            FinishAction.ShutDown => ShutDown(),
            _ => true,
        };
        if (!ok) Log.Write($"  Windows refused: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
        return ok;
    }

    /// <summary>A normal power-off: other programs are not forced to close, so they can still ask to save.</summary>
    static bool ShutDown()
    {
        if (!EnablePrivilege("SeShutdownPrivilege")) return false;
        const uint SHUTDOWN_POWEROFF = 0x8, SHUTDOWN_GRACE_OVERRIDE = 0x20;
        const uint SHTDN_REASON_FLAG_PLANNED = 0x80000000, SHTDN_REASON_MAJOR_APPLICATION = 0x00040000;
        uint r = InitiateShutdownW(null, null, 0, SHUTDOWN_POWEROFF | SHUTDOWN_GRACE_OVERRIDE,
            SHTDN_REASON_MAJOR_APPLICATION | SHTDN_REASON_FLAG_PLANNED);
        if (r != 0) Log.Write($"  shutdown refused: {new Win32Exception((int)r).Message}");
        return r == 0;
    }

    static bool EnablePrivilege(string name)
    {
        const uint TOKEN_ADJUST_PRIVILEGES = 0x20, TOKEN_QUERY = 0x8, SE_PRIVILEGE_ENABLED = 0x2;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var token)) return false;
        try
        {
            if (!LookupPrivilegeValueW(null, name, out var luid)) return false;
            var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
            return AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero) && Marshal.GetLastWin32Error() == 0;
        }
        finally { CloseHandle(token); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct TOKEN_PRIVILEGES { public uint PrivilegeCount; public long Luid; public uint Attributes; }

    [DllImport("powrprof.dll", SetLastError = true)] static extern bool SetSuspendState(bool hibernate, bool force, bool disableWakeEvent);
    [DllImport("powrprof.dll")] static extern bool IsPwrHibernateAllowed();
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint InitiateShutdownW(string? machine, string? message, uint gracePeriod, uint flags, uint reason);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool LookupPrivilegeValueW(string? system, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES newState, uint len, IntPtr prev, IntPtr retLen);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
}
