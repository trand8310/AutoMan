using Microsoft.Playwright;

namespace AutoMan.Desktop.Services;

public interface IPlaywrightDriverFactory
{
    Task<IPlaywright> CreateAsync();
}

public sealed class PlaywrightDriverFactory : IPlaywrightDriverFactory
{
    public Task<IPlaywright> CreateAsync() => Playwright.CreateAsync();
}
