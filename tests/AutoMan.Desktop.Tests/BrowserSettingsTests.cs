using System.IO;
using System.Text.Json;
using AutoMan.Desktop.Configuration;
using Serilog;

namespace AutoMan.Desktop.Browser;

public static class BrowserSettingsTests
{
    public static Task SettingsRoundTrip()
    {
        using var directory = new TestDirectory();
        var appPath = Path.Combine(directory.Path, "appsettings.json");
        var userPath = Path.Combine(directory.Path, "appsettings.user.json");
        var profile = Path.Combine(directory.Path, "fixture.json");
        var kernel = Path.Combine(directory.Path, "File", "chrome-win", "1.0", "chrome.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(kernel)!);
        // A path-only fixture. No executable is started and no browser download is needed.
        File.WriteAllBytes(kernel, []);
        var application = JsonSerializer.Serialize(new { Application = new { ChromiumExecutablePath = kernel } });
        File.WriteAllText(appPath, application);
        File.WriteAllText(userPath, "{}");
        var config = ApplicationConfiguration.Load(appPath);
        var store = new BrowserSettingsStore(config, Log.Logger);
        var baseline = store.Current;
        Assert(baseline.ExecutablePath == kernel && BrowserSettingsStore.CheckExecutable(baseline) is null,
            "The deployed browser path was not adopted.");
        Assert(BrowserSettingsStore.CheckExecutable(baseline with { ExecutablePath = kernel + ".missing.exe" }) is not null,
            "A missing browser was accepted.");
        Assert(BrowserSettingsStore.Validate(baseline with { DeviceScaleFactor = float.NaN }) is not null &&
               BrowserSettingsStore.Validate(baseline with { LaunchConcurrency = 0 }) is not null &&
               BrowserSettingsStore.Validate(baseline with { ExecutionTimeoutSeconds = 0 }) is not null &&
               BrowserSettingsStore.Validate(baseline with { RetentionDays = -1 }) is not null,
            "Invalid browser limits were accepted.");

        var changes = 0;
        store.Changed += _ => changes++;
        var vm = new BrowserSettingsViewModel(store);
        Assert(vm.Installations.Any(i => i.Path == kernel), "The configured browser was not listed.");
        vm.DesktopPresetCommand.Execute();
        vm.NavigationTimeoutSeconds = "bad";
        vm.SaveCommand.Execute();
        Assert(changes == 0 && vm.ValidationMessage.Length > 0 && store.Current == baseline && !File.Exists(store.SettingsPath),
            "An invalid draft changed the active settings.");
        vm.NavigationTimeoutSeconds = "9";
        vm.ExecutablePath = "";
        vm.RecordTrace = true;
        vm.SaveCommand.Execute();
        var expected = baseline with { Width = 1366, Height = 768, Mobile = false, UseDevice = false,
            DeviceScaleFactor = 1, NavigationTimeoutSeconds = 9, ExecutablePath = null, RecordTrace = true };
        Assert(changes == 1 && store.Current == expected && vm.ValidationMessage.Length == 0,
            "The Playwright default path or viewport preset was not saved.");
        Assert(new BrowserSettingsStore(config, Log.Logger).Current == expected, "An explicit null path lost precedence after reload.");

        vm.ExportProfile(profile);
        vm.ResetCommand.Execute();
        Assert(vm.ExecutablePath == kernel && !vm.RecordTrace && vm.Current == expected, "Reset committed an unconfirmed draft.");
        vm.ImportProfile(profile);
        Assert(vm.ExecutablePath == "" && vm.RecordTrace && vm.NavigationTimeoutSeconds == "9" &&
               vm.ValidationMessage.Length == 0 && changes == 1, "Profile import did not restore an isolated draft.");
        File.WriteAllText(profile, """{"LaunchConcurrency":8,"BearerToken":"private"}""");
        vm.ImportProfile(profile);
        Assert(vm.ValidationMessage.Length > 0 && vm.LaunchConcurrency == "2", "Invalid profile partially replaced the draft.");
        vm.ExportProfile(appPath);
        Assert(vm.ValidationMessage.Length > 0 && File.ReadAllText(appPath) == application && File.ReadAllText(userPath) == "{}",
            "The independent settings export replaced another configuration file.");

        var saved = File.ReadAllText(store.SettingsPath);
        using (File.Open(store.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            vm.Width = "420";
            vm.SaveCommand.Execute();
            Assert(changes == 1 && vm.ValidationMessage.Length > 0 && vm.Current == expected,
                "An unsuccessful disk replacement incorrectly published new browser options.");
        }
        Assert(File.ReadAllText(store.SettingsPath) == saved && Directory.GetFiles(directory.Path, "*.tmp").Length == 0,
            "An interrupted save corrupted the previous file or retained a temporary file.");
        File.WriteAllText(store.SettingsPath, "{");
        var recovered = new BrowserSettingsStore(config, Log.Logger);
        Assert(recovered.Current == baseline && recovered.LoadWarning.Length > 0 && File.ReadAllText(store.SettingsPath) == "{",
            "A corrupt user profile was not preserved for review.");
        return Task.CompletedTask;
    }

    private static void Assert(bool condition, string error)
    {
        if (!condition) throw new InvalidOperationException(error);
    }
}
