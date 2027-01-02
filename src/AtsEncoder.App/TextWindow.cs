using System.Windows;
using System.Windows.Controls;

namespace AtsEncoder.App;

/// <summary>A scrolling read-only text window, for release notes and licences. Works offline.</summary>
public sealed class TextWindow : Window
{
    public TextWindow(string title, string text)
    {
        Title = title;
        Width = 720;
        Height = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Style = (Style)Application.Current.FindResource("BaseWindow");
        var close = new Button { Content = "Close", IsCancel = true, IsDefault = true, MinWidth = 96, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        close.Click += (_, _) => Close();
        var box = new TextBox
        {
            Text = text,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = VerticalAlignment.Top,
            Padding = new Thickness(10),
            FontSize = 13.5,
        };
        box.SetResourceReference(BackgroundProperty, "PanelBg");
        var panel = new DockPanel { Margin = new Thickness(20, 16, 20, 16) };
        DockPanel.SetDock(close, Dock.Bottom);
        panel.Children.Add(close);
        panel.Children.Add(box);
        Content = panel;
    }
}
