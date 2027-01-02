using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using AtsEncoder.Core;
using Microsoft.Win32;

namespace AtsEncoder.App;

/// <summary>Light, Dark or the same as Windows. Swaps Themes\Light.xaml and Themes\Dark.xaml while the app runs;
/// everything that uses their colours with DynamicResource changes at once.</summary>
public static class ThemeManager
{
    static string _choice = Settings.ThemeSystem;
    static bool _started;

    public static bool IsDark { get; private set; }

    /// <summary>Call once, before the first window opens.</summary>
    public static void Start(string choice)
    {
        if (!_started)
        {
            _started = true;
            // Every window gets a title bar in the theme's colour, also ones opened later.
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((w, _) => ColourTitleBar((Window)w)));
            SystemEvents.UserPreferenceChanged += OnWindowsSettingChanged;
            Application.Current.Exit += (_, _) => SystemEvents.UserPreferenceChanged -= OnWindowsSettingChanged;
        }
        Apply(choice);
    }

    /// <summary>"light", "dark" or "system" (<see cref="Settings.Theme"/>).</summary>
    public static void Apply(string choice)
    {
        _choice = choice;
        bool dark = choice == Settings.ThemeDark || choice != Settings.ThemeLight && WindowsIsDark();
        var dictionaries = Application.Current.Resources.MergedDictionaries;
        int at = 0;
        while (at < dictionaries.Count && !IsPalette(dictionaries[at])) at++;
        if (at == dictionaries.Count) dictionaries.Insert(0, Load(dark));
        else if (dark != IsDark) dictionaries[at] = Load(dark);
        IsDark = dark;
        foreach (Window w in Application.Current.Windows) ColourTitleBar(w);
    }

    static ResourceDictionary Load(bool dark) =>
        new() { Source = new Uri($"pack://application:,,,/ATSEncoder;component/Themes/{(dark ? "Dark" : "Light")}.xaml") };

    static bool IsPalette(ResourceDictionary d) => d.Source?.OriginalString is { } s && (s.EndsWith("Light.xaml", StringComparison.Ordinal) || s.EndsWith("Dark.xaml", StringComparison.Ordinal));

    static void OnWindowsSettingChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General && _choice == Settings.ThemeSystem)
            Application.Current?.Dispatcher.BeginInvoke(() => Apply(_choice));
    }

    /// <summary>Windows: Settings, Personalisation, Colours, "Choose your default app mode".</summary>
    static bool WindowsIsDark()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is 0;
        }
        catch (Exception e) when (e is System.Security.SecurityException or IOException or UnauthorizedAccessException) { return false; }
    }

    static void ColourTitleBar(Window w)
    {
        var handle = new WindowInteropHelper(w).Handle;
        if (handle == IntPtr.Zero) return; // not shown yet: Loaded does it
        int on = IsDark ? 1 : 0;
        // 20 since Windows 10 2004, 19 before that. Older versions refuse both and keep a light title bar.
        if (DwmSetWindowAttribute(handle, 20, ref on, sizeof(int)) != 0) _ = DwmSetWindowAttribute(handle, 19, ref on, sizeof(int));
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
