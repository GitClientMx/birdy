using System.ComponentModel;
using System.IO;
using System.Windows;
using birdy.Core;
using Microsoft.Win32;

namespace birdy;

public partial class SettingsWindow : Window
{
    private readonly CredentialStore _credentials;

    public SettingsWindow(AppSettings settings, CredentialStore credentials)
    {
        InitializeComponent();
        Settings = settings;
        _credentials = credentials;
        HostBox.Text = settings.CameraHost;
        PortBox.Text = settings.CameraPort.ToString();
        FolderBox.Text = settings.LibraryFolder;
        ServerBox.Text = settings.ServerAddress;
        Go2RtcBox.Text = settings.Go2RtcPath;

        if (credentials.Load() is { } login)
        {
            UserNameBox.Text = login.UserName;
            PasswordBox.Password = login.Password;
        }
    }

    public AppSettings Settings { get; private set; }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Map voor de opnames" };

        if (dialog.ShowDialog(this) == true)
        {
            FolderBox.Text = dialog.FolderName;
        }
    }

    private void BrowseGo2RtcButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "go2rtc kiezen", Filter = "Programma's|*.exe" };

        if (dialog.ShowDialog(this) == true)
        {
            Go2RtcBox.Text = dialog.FileName;
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(PortBox.Text, out var port) || port is < 1 or > 65535)
        {
            ErrorText.Text = "De poort is een getal van 1 tot en met 65535.";
            return;
        }

        if (!Path.IsPathFullyQualified(FolderBox.Text.Trim()))
        {
            ErrorText.Text = "Kies een volledige map, zoals C:\\Vogels.";
            return;
        }

        var go2RtcPath = Go2RtcBox.Text.Trim();

        if (go2RtcPath.Length > 0 && !File.Exists(go2RtcPath))
        {
            ErrorText.Text = "Het programma go2rtc is niet gevonden.";
            return;
        }

        var server = ServerBox.Text.Trim();
        var withScheme = server.Contains("://", StringComparison.Ordinal) ? server : "http://" + server;

        if (server.Length > 0 && !Uri.TryCreate(withScheme, UriKind.Absolute, out _))
        {
            ErrorText.Text = "Het serveradres klopt niet. Gebruik iets als http://192.168.1.16:8080.";
            return;
        }

        var settings = Settings with
        {
            CameraHost = HostBox.Text.Trim(),
            CameraPort = port,
            LibraryFolder = FolderBox.Text.Trim(),
            ServerAddress = server,
            Go2RtcPath = go2RtcPath,
        };

        try
        {
            if (UserNameBox.Text.Length > 0)
            {
                _credentials.Save(UserNameBox.Text, PasswordBox.Password);
            }

            settings.Save(AppSettings.DefaultPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception)
        {
            ErrorText.Text = $"Opslaan lukt niet: {exception.Message}";
            return;
        }

        Settings = settings;
        DialogResult = true;
    }
}
