using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using AWXDownloader.Core;

namespace AWXDownloader.App;

public partial class ConvertWindow : Window
{
    private readonly string _ffmpeg;
    private readonly string _input;
    private CancellationTokenSource? _running;
    private string? _output;

    public ConvertWindow(string ffmpeg, string input)
    {
        InitializeComponent();
        _ffmpeg = ffmpeg;
        _input = input;
        NameText.Text = Path.GetFileName(input);
        PresetBox.ItemsSource = Enum.GetValues<ConversionPreset>().Select(Ffmpeg.DescribePreset).ToList();
        PresetBox.SelectedIndex = 0;
    }

    private async void OnConvert(object sender, RoutedEventArgs e)
    {
        var preset = (ConversionPreset)PresetBox.SelectedIndex;
        _running = new CancellationTokenSource();
        ConvertButton.IsEnabled = PresetBox.IsEnabled = false;
        ShowButton.Visibility = Visibility.Collapsed;
        Progress.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = true;
        Progress.Value = 0;
        SetStatus("Converting…", isError: false);

        var progress = new Progress<double>(value =>
        {
            Progress.IsIndeterminate = false;
            Progress.Value = value;
            if (_running is not null) SetStatus($"Converting… {Math.Floor(value * 100):0}%", isError: false);
        });

        try
        {
            _output = await Task.Run(() => Ffmpeg.ConvertAsync(_ffmpeg, _input, preset, progress, _running.Token));
            Progress.Value = 1;
            SetStatus($"Saved as {Path.GetFileName(_output)}", isError: false);
            ShowButton.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException)
        {
            SetStatus("Conversion cancelled. Nothing was saved.", isError: false);
            Progress.Visibility = Visibility.Hidden;
        }
        catch (DownloadFailedException ex)
        {
            SetStatus(ex.Message, isError: true);
            Progress.Visibility = Visibility.Hidden;
        }
        finally
        {
            _running.Dispose();
            _running = null;
            Progress.IsIndeterminate = false;
            ConvertButton.IsEnabled = PresetBox.IsEnabled = true;
            CloseButton.Content = "Close";
        }
    }

    private void SetStatus(string text, bool isError)
    {
        StatusText.Text = text;
        StatusText.Foreground = (System.Windows.Media.Brush)FindResource(isError ? "Danger" : "Ink");
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        if (_running is not null) _running.Cancel(); // stops ffmpeg; the window stays open to say so
        else Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _running?.Cancel();
        base.OnClosing(e);
    }

    private void OnShow(object sender, RoutedEventArgs e)
    {
        if (_output is not null && File.Exists(_output)) Process.Start("explorer.exe", $"/select,\"{_output}\"");
    }
}
