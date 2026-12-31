using Microsoft.Win32;

namespace AtsEncoder.Core;

/// <summary>
/// The right-click menu, as a classic per-user registry menu (HKCU, no administrator rights).
/// On Windows 11 it appears under "Show more options". An IExplorerCommand DLL in a signed
/// MSIX package replaces this later; it reads menu.json, which the app already writes.
/// </summary>
public static class ShellMenu
{
    const string Verb = "ATSEncoder";
    static readonly string[] Targets =
        [.. OutputNamer.VideoExtensions.Select(e => $@"Software\Classes\SystemFileAssociations\{e}\shell\{Verb}"), $@"Software\Classes\Directory\shell\{Verb}"];

    public sealed record Item(string Key, string Title, string Arguments);

    /// <summary>What the menu shows for these settings. Empty when it is turned off.</summary>
    public static IReadOnlyList<Item> Items(ContextMenuSettings menu, int sizeLimitMb, bool includeOpen)
    {
        if (!menu.Enabled || !menu.IsValid) return [];
        var choices = menu.OrderedChoices.ToList();
        bool single = choices.Count == 1;
        var items = new List<Item>();
        foreach (var c in choices)
        {
            if (c == "under")
                items.Add(new Item("5under", single ? $"ATS Encoder: Under {sizeLimitMb} MB" : $"Under {sizeLimitMb} MB", "--size-limit --start"));
            else
            {
                var q = Qualities.FromKey(c)!.Value;
                var title = single ? $"ATS Encoder: {q.MenuName()}"
                    : $"{q.MenuName()} (about {Math.Round(q.TypicalSaving() * 100)}% smaller)";
                items.Add(new Item($"{(int)q - 16}{c}", title, $"--quality {c} --start"));
            }
        }
        if (!single && menu.ShowOpen && includeOpen) items.Add(new Item("9open", "Open in ATS Encoder", ""));
        return items;
    }

    /// <summary>Writes the menu for the current settings, replacing what was there.</summary>
    public static void Apply(Settings s, string exePath)
    {
        Remove();
        var items = Items(s.ContextMenu, s.DefaultSizeLimit.Mb, includeOpen: true);
        if (items.Count == 0) return;
        foreach (var key in Targets)
        {
            using var root = Registry.CurrentUser.CreateSubKey(key);
            root.SetValue("Icon", $"\"{exePath}\",0");
            if (items.Count == 1)
            {
                root.SetValue("MUIVerb", items[0].Title);
                using var cmd = root.CreateSubKey("command");
                cmd.SetValue("", Command(exePath, items[0].Arguments));
                continue;
            }
            root.SetValue("MUIVerb", "Compress with ATS Encoder");
            root.SetValue("SubCommands", "");
            using var shell = root.CreateSubKey("shell");
            foreach (var item in items)
            {
                using var sub = shell.CreateSubKey(item.Key);
                sub.SetValue("MUIVerb", item.Title);
                if (item.Key == "9open") sub.SetValue("CommandFlags", 0x20, RegistryValueKind.DWord); // separator before
                using var cmd = sub.CreateSubKey("command");
                cmd.SetValue("", Command(exePath, item.Arguments));
            }
        }
    }

    static string Command(string exe, string args) => $"\"{exe}\" {args} --path \"%1\"".Replace("  ", " ");

    public static void Remove()
    {
        foreach (var key in Targets)
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false); }
            catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException) { Log.Write($"Menu: {e.Message}"); }
        }
    }
}
