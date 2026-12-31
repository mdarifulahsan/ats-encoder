using System.Windows;
using System.Windows.Threading;
using AtsEncoder.Core;

namespace AtsEncoder.App;

/// <summary>The 60-second countdown before the action chosen under When finished. DialogResult
/// is true when the action should run: the countdown reached 0 or the user pressed the action button. Cancel is the
/// default button, so a stray Enter never shuts the computer down.</summary>
public partial class CountdownWindow : Window
{
    readonly FinishAction _action;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    int _left = FinishActions.CountdownSeconds;

    public CountdownWindow(FinishAction action, string summary)
    {
        InitializeComponent();
        _action = action;
        Heading.Text = summary;
        NowButton.Content = action.NowLabel();
        Bar.Maximum = FinishActions.CountdownSeconds;
        Update();
        _timer.Tick += (_, _) =>
        {
            if (--_left <= 0) { _timer.Stop(); DialogResult = true; return; }
            Update();
        };
        Loaded += (_, _) => _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    void Update()
    {
        Message.Text = _action.CountdownText(_left);
        Bar.Value = FinishActions.CountdownSeconds - _left;
    }

    void OnNow(object sender, RoutedEventArgs e) => DialogResult = true;
}
