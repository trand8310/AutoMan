namespace AutoMan.Core;

public sealed class RunnerOptions
{
    public bool DemoMode { get; set; } = true;
    public bool ProxyMode { get; set; }
    public bool ProxyRealIp { get; set; }
    public bool ProxyIpDetails { get; set; }
    public bool HiddenMode { get; set; }
    public string FetchUrl { get; set; } = "";
    public string TaskName { get; set; } = "";
    public string ExecuteUrl { get; set; } = "";
    public string ResultUrl { get; set; } = "";
    public string IpUrl { get; set; } = "";
    public string DeviceUrl { get; set; } = "";
    public double Multiplier { get; set; } = 1;
    public int ExecutionIntervalMs { get; set; } = 0;
    public int FetchIntervalMs { get; set; } = 0;
    public int UvIntervalMs { get; set; } = 0;
    public string BearerToken { get; set; } = "";
    public int ConsumerCount { get; set; } = 4;
    public int QueueCapacity { get; set; } = 100;
    public int PollIntervalMs { get; set; } = 1000;
    public int RequestTimeoutSeconds { get; set; } = 30;

    public void Validate() => Validate(requireExecuteUrl: false);

    public void Validate(bool requireExecuteUrl)
    {
        if (ConsumerCount is <= 0 or > 256) throw new ArgumentOutOfRangeException(nameof(ConsumerCount), "ConsumerCount must be between 1 and 256.");
        if (QueueCapacity is <= 0 or > 100_000) throw new ArgumentOutOfRangeException(nameof(QueueCapacity), "QueueCapacity must be between 1 and 100000.");
        if (PollIntervalMs <= 0) throw new ArgumentOutOfRangeException(nameof(PollIntervalMs));
        if (RequestTimeoutSeconds <= 0 || RequestTimeoutSeconds > int.MaxValue / 1000)
            throw new ArgumentOutOfRangeException(nameof(RequestTimeoutSeconds));
        if (!double.IsFinite(Multiplier) || Multiplier is < 0.1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(Multiplier));
        if (ExecutionIntervalMs is < 0 or > 3_600_000)
            throw new ArgumentOutOfRangeException(nameof(ExecutionIntervalMs));
        if (FetchIntervalMs is < 0 or > 3_600_000)
            throw new ArgumentOutOfRangeException(nameof(FetchIntervalMs));
        if (UvIntervalMs is < 0 or > 3_600_000)
            throw new ArgumentOutOfRangeException(nameof(UvIntervalMs));
        if (!string.IsNullOrEmpty(IpUrl)) ValidateUrl(IpUrl, nameof(IpUrl));
        if (!string.IsNullOrEmpty(DeviceUrl)) ValidateUrl(DeviceUrl, nameof(DeviceUrl));
        if ((TaskName ?? "").Length > 256 || (TaskName ?? "").Any(char.IsControl))
            throw new ArgumentException("Task name must be at most 256 characters and contain no control characters.", nameof(TaskName));
        if (!string.IsNullOrEmpty(FetchUrl)) ValidateFetchUrl(FetchUrl);
        if (!string.IsNullOrEmpty(ExecuteUrl)) ValidateUrl(ExecuteUrl, nameof(ExecuteUrl));
        if (!string.IsNullOrEmpty(ResultUrl)) ValidateUrl(ResultUrl, nameof(ResultUrl));
        if (!DemoMode)
        {
            ValidateFetchUrl(FetchUrl);
            if (requireExecuteUrl) ValidateUrl(ExecuteUrl, nameof(ExecuteUrl));
            if (ProxyMode && string.IsNullOrWhiteSpace(ExecuteUrl) && string.IsNullOrWhiteSpace(IpUrl))
                throw new ArgumentException("An IP endpoint is required for proxy mode.", nameof(ProxyMode));
        }
        if ((BearerToken ?? "").Contains('\r') || (BearerToken ?? "").Contains('\n'))
            throw new ArgumentException("Bearer token contains a line break.", nameof(BearerToken));
    }

    private static void ValidateFetchUrl(string? value) =>
        ValidateUrl(value?.Replace("{taskName}", "template%20name", StringComparison.Ordinal), nameof(FetchUrl));

    private static void ValidateUrl(string? value, string name)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("An absolute HTTP or HTTPS URL is required.", name);
    }

    internal RunnerOptions Copy() => (RunnerOptions)MemberwiseClone();
}
