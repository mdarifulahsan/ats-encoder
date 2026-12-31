using System.Windows;

namespace AtsEncoder.App;

/// <summary>
/// A Segoe Fluent Icons (Windows 11) or Segoe MDL2 Assets (Windows 10) glyph shown before a button's label.
/// Set <c>local:Icon.Glyph="&amp;#xE710;"</c> on any button that uses the app's button styles.
/// Codes: https://learn.microsoft.com/windows/apps/design/style/segoe-fluent-icons-font
/// </summary>
public static class Icon
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.RegisterAttached(
        "Glyph", typeof(string), typeof(Icon), new PropertyMetadata(null));

    public static string? GetGlyph(DependencyObject d) => (string?)d.GetValue(GlyphProperty);
    public static void SetGlyph(DependencyObject d, string? value) => d.SetValue(GlyphProperty, value);

    // The glyphs used in code; the XAML writes the same codes directly.
    public const string Play = "";
    public const string Pause = "";
    public const string Volume = "";
    public const string Mute = "";
}
