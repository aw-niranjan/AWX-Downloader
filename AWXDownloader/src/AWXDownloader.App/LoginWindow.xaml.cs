using System.Windows;
using AWXDownloader.Core;

namespace AWXDownloader.App;

public partial class LoginWindow : Window
{
    private readonly SiteLogin? _existing;

    public SiteLogin? Result { get; private set; }

    public LoginWindow(SiteLogin? existing)
    {
        InitializeComponent();
        L.Apply(this);
        _existing = existing;
        if (existing is not null)
        {
            HostBox.Text = existing.Host;
            UserBox.Text = existing.UserName;
            PasswordHint.Text = L.T("A password is saved. Leave this empty to keep it.");
        }
        Loaded += (_, _) => HostBox.Focus();
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var host = SiteLogin.NormalizeHost(HostBox.Text);
        if (host.Length == 0 || Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            ShowError(L.T("Enter the website's name, for example files.example.com."));
            return;
        }
        if (UserBox.Text.Trim().Length == 0)
        {
            ShowError(L.T("Enter the user name for this site."));
            return;
        }
        // The typed password leaves this window only in encrypted form.
        var password = PasswordBox.Password.Length > 0 ? Secret.Protect(PasswordBox.Password) : _existing?.PasswordProtected ?? "";
        if (password.Length == 0)
        {
            ShowError(L.T("Enter the password for this site."));
            return;
        }
        Result = new SiteLogin { Host = host, UserName = UserBox.Text.Trim(), PasswordProtected = password };
        DialogResult = true;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
