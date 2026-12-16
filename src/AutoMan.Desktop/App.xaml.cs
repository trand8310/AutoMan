using System.IO;
using System.Windows;
using System.Windows.Threading;
using AutoMan.Core;
using AutoMan.Desktop.Browser;
using AutoMan.Desktop.Configuration;
using AutoMan.Desktop.Services;
using Prism.DryIoc;
using Prism.Ioc;
using Serilog;
using Serilog.Formatting.Json;

namespace AutoMan.Desktop;

public partial class App : PrismApplication
{
    protected override void RegisterTypes(IContainerRegistry containerRegistry)
    {
        var applicationConfiguration = ApplicationConfiguration.Load();
        var logging = applicationConfiguration.Logging;
        Directory.CreateDirectory(AppPaths.LogDirectory);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Is(logging.MinimumLevel)
            .Enrich.WithProperty("Application", "AutoMan")
            .Enrich.WithProperty("Framework", ".NET 10")
            .WriteTo.Async(sink => sink.File(
                new JsonFormatter(renderMessage: true),
                Path.Combine(AppPaths.LogDirectory, "automan-.jsonl"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: logging.RetainedFileCountLimit,
                fileSizeLimitBytes: logging.FileSizeLimitBytes,
                rollOnFileSizeLimit: true,
                shared: false), bufferSize: logging.BufferSize, blockWhenFull: false)
            .CreateLogger();

        if (!string.IsNullOrEmpty(applicationConfiguration.LoadWarning))
            Log.Warning("Application settings load failed; using defaults. ExceptionType={ExceptionType}", applicationConfiguration.LoadWarning);

        containerRegistry.RegisterInstance<ApplicationConfiguration>(applicationConfiguration);
        containerRegistry.RegisterInstance<Serilog.ILogger>(Log.Logger);
        containerRegistry.RegisterInstance<Dispatcher>(Dispatcher);
        containerRegistry.RegisterInstance<ISettingsService>(new JsonSettingsService(Log.Logger));
        containerRegistry.RegisterSingleton<RuntimeOptionsStore>();
        containerRegistry.RegisterSingleton<ApplicationSettings>();
        containerRegistry.RegisterSingleton<SettingsViewModel>();
        containerRegistry.RegisterSingleton<IPlaywrightDriverFactory, PlaywrightDriverFactory>();
        containerRegistry.RegisterSingleton<ChromiumTaskExecution>();
        containerRegistry.RegisterSingleton<BrowserSettingsStore>();
        containerRegistry.RegisterSingleton<BrowserAdmission>();
        containerRegistry.RegisterSingleton<BrowserRuntime>();
        containerRegistry.RegisterSingleton<PlaywrightTaskProcessor>();
        containerRegistry.RegisterSingleton<IBrowserDebugService>(provider => provider.Resolve<PlaywrightTaskProcessor>());
        containerRegistry.RegisterSingleton<ITaskRunnerFactory, TaskRunnerFactory>();
        containerRegistry.RegisterSingleton<ITaskExecutionService, TaskExecutionService>();
        containerRegistry.RegisterSingleton<MainViewModel>();
        containerRegistry.RegisterSingleton<MainWindow>();
        Log.Information("Application started with Prism DryIoc, WPF-UI and MaterialDesignThemes");
    }

    protected override Window CreateShell() => Container.Resolve<MainWindow>();

    protected override void OnExit(ExitEventArgs e)
    {
        Log.Information("Application exiting with code {ExitCode}", e.ApplicationExitCode);
        try { base.OnExit(e); }
        finally { Log.CloseAndFlush(); }
    }
}
