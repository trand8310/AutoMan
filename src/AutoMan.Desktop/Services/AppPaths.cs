using System.IO;

namespace AutoMan.Desktop.Services;

public static class AppPaths
{
    public static string DataDirectory
    {
        get
        {
            var overrideDirectory = Environment.GetEnvironmentVariable("AUTOMAN_DATA_DIR");
            return string.IsNullOrWhiteSpace(overrideDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoMan")
                : Path.GetFullPath(overrideDirectory);
        }
    }

    public static string ApplicationSettingsPath => Path.Combine(AppContext.BaseDirectory, "appsettings.json");

    public static string LogDirectory => Path.Combine(DataDirectory, "logs");
}
