namespace AutoMan.Core.ProxyManagement;

internal sealed class ProxyProviderConfigurationException()
    : InvalidOperationException("The proxy provider configuration could not be loaded. Check ProxyManagement/providers.json.");
