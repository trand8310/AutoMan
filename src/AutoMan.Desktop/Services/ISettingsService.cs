using AutoMan.Core;

namespace AutoMan.Desktop.Services;

public interface ISettingsService
{
    RunnerOptions Load();
    void Save(RunnerOptions options);
    string SettingsPath { get; }
}
