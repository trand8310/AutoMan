using System.Text.Json;

namespace AutoMan.Core.ProxyManagement;

internal enum ProxyResponseFormat { Auto, Text, Json }

internal sealed class ProxyProviderRule
{
    public string Url { get; init; } = "";
    public ProxyResponseFormat Format { get; init; }
    public string? DataPath { get; init; }
    public string? AddressField { get; init; }
    public string? PortField { get; init; }
    public string? SchemeField { get; init; }
    public string? UsernameField { get; init; }
    public string? PasswordField { get; init; }
    public string? RealIpField { get; init; }
    public string? NetworkField { get; init; }
    public string? ExpiresAtField { get; init; }
    public Dictionary<string, string>? JsonQuery { get; init; }
    public Dictionary<string, string>? RealIpQuery { get; init; }
    public string? DefaultScheme { get; init; }
    public string? SuccessPath { get; init; }
    public JsonElement SuccessValue { get; init; }
}
