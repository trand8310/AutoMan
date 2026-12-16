using System.Text.Json;
using System.Text.Json.Serialization;
using AutoMan.Core.ProxyManagement;

namespace AutoMan.Core;

/// <summary>
/// A normalized fetched task. Payload is the explicit legacy payload when supplied;
/// otherwise it is a detached clone of the complete flat task record.
/// </summary>
public sealed record TaskItem(string Id = "", string Type = "", JsonElement Payload = default)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TaskExecutionContext? Context { get; init; }

    /// <summary>Normalized UV count. Missing UV on the fetch wire remains null and executes once.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Uv { get; init; }

    [JsonIgnore]
    internal string? DeviceType { get; init; }
}

public sealed record TaskExecutionContext(
    double Multiplier,
    JsonElement? Ip,
    JsonElement? Device,
    long ConfigVersion)
{
    [JsonPropertyName("ipDetails"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProxyIpDetails? IpDetails { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? UvIndex { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? UvCount { get; init; }
}

public sealed record TaskResult(
    string TaskId,
    bool Success,
    string? Error,
    int ConsumerId,
    DateTimeOffset FinishedAt)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? UvCount { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? UvSucceeded { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? UvFailed { get; init; }
}

public sealed record RunnerSnapshot(
    long Fetched,
    long Succeeded,
    long Failed,
    int Queued,
    int Active,
    string State)
{
    public long UvSucceeded { get; init; }
    public long UvFailed { get; init; }
    public int UvActive { get; init; }
    public long Reported { get; init; }
    public long ReportFailed { get; init; }
    [JsonIgnore]
    public ProxyEndpoint? LatestProxy { get; init; }
    [JsonIgnore]
    public ProxyIpDetails? LatestIpDetails { get; init; }
}
