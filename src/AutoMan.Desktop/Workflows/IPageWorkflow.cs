using AutoMan.Core;
using AutoMan.Desktop.Browser;
using Microsoft.Playwright;

namespace AutoMan.Desktop.Workflows;

/// <summary>Runs after initial navigation. Return the active page for final checks and dwell time.</summary>
public interface IPageWorkflow
{
    Task<IPage> ExecuteAsync(IPage page, TaskItem task, BrowserOptions settings,
        Action<string> stage, Action<string> output, CancellationToken cancellationToken);
}

public sealed class WorkflowAssertionException(string message) : Exception(message);
