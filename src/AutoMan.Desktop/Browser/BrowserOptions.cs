namespace AutoMan.Desktop.Browser;

/// <summary>Captured once per parent task or manual run. Browser settings never enter the HTTP wire model.</summary>
public sealed record BrowserOptions
{
    public string? ExecutablePath { get; init; }
    public int LaunchConcurrency { get; init; } = 2;
    public int LaunchTimeoutSeconds { get; init; } = 30;
    public int NavigationTimeoutSeconds { get; init; } = 30;
    public int ActionTimeoutSeconds { get; init; } = 10;
    public int ExecutionTimeoutSeconds { get; init; } = 120;
    public int AfterLoadDelayMs { get; init; }
    public int Width { get; init; } = 412;
    public int Height { get; init; } = 915;
    public float DeviceScaleFactor { get; init; } = 2.625f;
    public bool Mobile { get; init; } = true;
    public bool UseDevice { get; init; } = true;
    public bool TileWindows { get; init; }
    public bool CaptureOnFailure { get; init; } = true;
    public bool RecordTrace { get; init; }
    public int MinAvailableMemoryMb { get; init; } = 512;
    public int RetentionDays { get; init; } = 7;
}
