using System.Runtime.Versioning;
using birdy.Core;

namespace birdy.Tests;

public class SettingsTests
{
    [Fact]
    public void SavesAndLoadsSettings()
    {
        using var folder = new TemporaryFolder();
        var path = Path.Combine(folder.Path, "sub", "settings.json");
        var settings = new AppSettings { CameraHost = "camera.local", CameraPort = 1234, LibraryFolder = "birds" };

        Assert.Equal(new AppSettings(), AppSettings.Load(path));
        settings.Save(path);

        Assert.Equal(settings, AppSettings.Load(path));
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void SavesLoadsAndDeletesCredentials()
    {
        var store = new CredentialStore($"birdy/test-{Guid.NewGuid()}");
        Assert.Null(store.Load());

        try
        {
            store.Save("test-user", "test-pässword");
            var credential = store.Load();

            Assert.Equal("test-user", credential?.UserName);
            Assert.Equal("test-pässword", credential?.Password);
        }
        finally
        {
            store.Delete();
        }

        Assert.Null(store.Load());
    }

    /// <summary>The Credential Manager only exists on Windows; the CI runs on Linux.</summary>
    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute() => Skip = OperatingSystem.IsWindows() ? null : "Needs Windows";
    }
}
