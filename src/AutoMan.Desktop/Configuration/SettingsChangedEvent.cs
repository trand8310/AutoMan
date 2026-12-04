using Prism.Events;

namespace AutoMan.Desktop.Configuration;

/// <summary>Metadata only: never carries credentials or endpoint addresses.</summary>
public sealed record SettingsChange(long Version, DateTimeOffset ChangedAt);

public sealed class SettingsChangedEvent : PubSubEvent<SettingsChange> { }
