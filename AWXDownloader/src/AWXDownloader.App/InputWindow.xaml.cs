using System.Windows;

namespace AWXDownloader.App;

/// <summary>Asks for one line of text. The caller's check decides whether it is acceptable.</summary>
public partial class InputWindow : Window
{
    private readonly Func<string, string?> _validate;

    public string Value => ValueBox.Text.Trim();

    /// <param name="validate">Returns an error message to show, or null when the value is fine.</param>
    public InputWindow(string title, string prompt, string hint, string initial, string okLabel, Func<string, string?> validate)
    {
        InitializeComponent();
        L.Apply(this);
        Title = title;
        PromptText.Text = prompt;
        HintText.Text = hint;
        ValueBox.Text = initial;
        OkButton.Content = okLabel;
        _validate = validate;
        Loaded += (_, _) =>
        {
            ValueBox.Focus();
            ValueBox.SelectAll();
        };
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        var error = _validate(Value);
        if (error is null)
        {
            DialogResult = true;
            return;
        }
        ErrorText.Text = error;
        ErrorText.Visibility = Visibility.Visible;
    }
}
