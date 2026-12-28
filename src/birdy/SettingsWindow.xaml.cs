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

        var settings = Settings with
        {
            CameraHost = HostBox.Text.Trim(),
            CameraPort = port,
            LibraryFolder = FolderBox.Text.Trim(),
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
