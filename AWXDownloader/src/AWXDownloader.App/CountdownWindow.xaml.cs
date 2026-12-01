using System.Windows;
using System.Windows.Threading;

namespace AWXDownloader.App;

/// <summary>
/// Gives the user thirty seconds to stop an automatic action (sleep, shut down, close).
/// The dialog result is true only when the action should go ahead.
/// </summary>
public partial class CountdownWindow : Window
{
    private readonly string _action;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _secondsLeft = 30;

    /// <param name="action">What is about to happen, phrased to follow "is about to", e.g. "shut down this PC".</param>
    public CountdownWindow(string action, string nowLabel)
    {
        InitializeComponent();
        _action = action;
        NowButton.Content = nowLabel;
        UpdateText();
        _timer.Tick += (_, _) =>
        {
            _secondsLeft--;
            if (_secondsLeft <= 0)
            {
                _timer.Stop();
                DialogResult = true;
                return;
            }
            UpdateText();
        };
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    private void UpdateText() =>
        CountdownText.Text = $"AWX Downloader is about to {_action} in {_secondsLeft} second{(_secondsLeft == 1 ? "" : "s")}. Choose Cancel to stop that.";

    private void OnNow(object sender, RoutedEventArgs e) => DialogResult = true;
}
