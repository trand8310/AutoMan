using System.IO;
using System.Text.Json;
using AutoMan.Core;
using AutoMan.Desktop.Browser;
using AutoMan.Desktop.Services;
using AutoMan.Desktop.Workflows;
using Microsoft.Playwright;

namespace AutoMan.Desktop.Tests;

public static class WorkflowTests
{
    private static TaskItem Item(string json) => new("test", "fixture", JsonSerializer.Deserialize<JsonElement>(json));

    public static Task Run()
    {
        var execution = new ChromiumTaskExecution();
        var defaults = new BrowserOptions();
        var original = Item("""{"url":"https://workflow.invalid/","sleep":"0-1"}""");
        _ = new StepWorkflow(original.Payload);
        _ = new StepWorkflow(Item("""
            {"steps":[{"action":"fill","selector":"#input","value":""},{"action":"popup","selector":"#go"},{"action":"closePage"}]}
            """).Payload);
        foreach (var invalid in new[]
        {
            """{"steps":{}}""", """{"steps":[null]}""",
            """{"steps":[{"action":"script","value":"not permitted"}]}""",
            """{"steps":[{"action":0,"selector":"a"}]}""",
            """{"steps":[{"action":"fill","selector":"#name"}]}""",
            """{"steps":[{"action":"click","selector":"a","timeoutMs":0}]}""",
            """{"steps":[{"action":"download","selector":"a","path":"sample"}]}""",
            """{"steps":[{"action":"text","frame":"iframe"}]}""",
            """{"steps":[{"action":"assertVisible","selector":"#ready"},{"action":"closePage"}]}"""
        })
        {
            try { _ = new StepWorkflow(Item(invalid).Payload); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("Invalid workflow was accepted.");
        }

        BrowserNewContextOptions Display(string device, BrowserOptions? options = null)
        {
            var item = original with { Context = new(1, null, JsonSerializer.Deserialize<JsonElement>(device), 1) };
            var context = new BrowserNewContextOptions();
            execution.ConfigureBrowserContext(item, context, options ?? defaults);
            return context;
        }

        const string physical = """{"data":[{"sw":1080,"sh":"2400","ratio":3}]}""";
        Check(Display(physical) is { ViewportSize: { Width: 360, Height: 800 }, DeviceScaleFactor: 3, HasTouch: true },
            "Physical dimensions were not converted to CSS pixels.");
        Check(Display("""{"device":{"cssWidth":430,"cssHeight":935,"sw":1080,"sh":2400,"dpr":"2"}}""")
            is { ScreenSize: { Width: 430, Height: 935 }, DeviceScaleFactor: 2 }, "CSS override was ignored.");
        Check(Display("""{"viewport":{"width":375,"height":812},"deviceScaleFactor":3}""")
            is { ViewportSize: { Width: 375, Height: 812 }, DeviceScaleFactor: 3 }, "Nested viewport was ignored.");
        Check(Display("""{"width":0,"height":999999,"dpr":"NaN"}""")
            is { ViewportSize: { Width: 412, Height: 915 }, DeviceScaleFactor: 2.625f }, "Invalid display was applied.");
        Check(Display(physical, defaults with { UseDevice = false, Mobile = false, Width = 1280, Height = 720, DeviceScaleFactor = 1 })
            is { ViewportSize: { Width: 1280, Height: 720 }, IsMobile: false, HasTouch: false, AcceptDownloads: false },
            "Desktop profile did not retain its configured dimensions and download policy.");
        var launch = new BrowserTypeLaunchOptions { Headless = true };
        execution.ConfigureBrowserLaunch(original, launch, defaults with { TileWindows = true, LaunchTimeoutSeconds = 6 }, 2);
        Check(launch.Headless == true && launch.Timeout == 6000 &&
              launch.Args!.Any(a => a.StartsWith("--window-position=", StringComparison.Ordinal)),
            "Launch settings did not take effect.");
        return Task.CompletedTask;
    }

    // Opt in with a local Chromium. Every request resolves to the in-memory fixture.
    public static async Task RunBrowserAsync(string chromiumPath)
    {
        var task = Item("""
            {"url":"https://workflow.invalid/","sleep":"0-0","steps":[
                {"action":"wait","selector":"#name"},
                {"action":"fill","selector":"#name","value":"fixture-only"},
                {"action":"click","selector":"#next"},
                {"action":"assertUrl","value":"/next"},
                {"action":"back"},
                {"action":"assertText","frame":"#frame","selector":"p","value":"inside"},
                {"action":"popup","selector":"#open"},
                {"action":"assertVisible","selector":"h1"},
                {"action":"text","selector":"h1"},
                {"action":"closePage"},
                {"action":"download","selector":"#download"}
            ]}
            """);
        var execution = new ChromiumTaskExecution();
        var options = new BrowserOptions { ActionTimeoutSeconds = 5, NavigationTimeoutSeconds = 5 };
        using var playwright = await Playwright.CreateAsync();
        var launch = new BrowserTypeLaunchOptions { Headless = true, ExecutablePath = chromiumPath };
        execution.ConfigureBrowserLaunch(task, launch, options, 1);
        await using var browser = await playwright.Chromium.LaunchAsync(launch);
        var contextOptions = new BrowserNewContextOptions();
        execution.ConfigureBrowserContext(task, contextOptions, options);
        await using var context = await browser.NewContextAsync(contextOptions);
        await context.RouteAsync("**/*", route =>
        {
            var path = new Uri(route.Request.Url).AbsolutePath;
            return route.FulfillAsync(new()
            {
                Status = path == "/missing" ? 404 : 200,
                ContentType = "text/html",
                Body = path switch
                {
                    "/" => """
                        <input id="name"><a id="next" href="/next">Next</a>
                        <iframe id="frame" srcdoc="<p>inside frame</p>"></iframe>
                        <a id="open" target="_blank" href="/popup">Open</a>
                        <a id="download" download="example.txt" href="/file">Download</a>
                        """,
                    "/popup" => "<h1>Popup result</h1>",
                    _ => "<p>Fixture</p>"
                }
            });
        });
        var page = await context.NewPageAsync();
        var stages = new List<string>();
        var output = new List<string>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await execution.ExecuteAsync(page, task, options, stages.Add, output.Add, deadline.Token);
        Check(output.Count == 2 && output[0] == "Popup result" && output[1].Contains("下载"),
            "The popup text and download results were not produced.");
        Check(context.Pages.Count == 1 && !stages.Any(s => s.Contains("fixture-only") || s.Contains("#name")),
            "A popup was orphaned or step data leaked into stage names.");

        async Task Expect<T>(TaskItem item, CancellationToken token) where T : Exception
        {
            try { await execution.ExecuteAsync(page, item, options, stages.Add, output.Add, token); }
            catch (T) { return; }
            throw new InvalidOperationException($"Expected {typeof(T).Name}.");
        }
        await Expect<WorkflowAssertionException>(Item("""
            {"url":"https://workflow.invalid/","steps":[{"action":"assertText","selector":"#next","value":"never","timeoutMs":300}]}
            """), deadline.Token);
        await Expect<PlaywrightException>(Item("""{"url":"https://workflow.invalid/missing"}"""), deadline.Token);
        await Expect<OperationCanceledException>(task, new CancellationToken(canceled: true));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
