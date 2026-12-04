using AutoMan.Core;

namespace AutoMan.Desktop.Services;

public interface ITaskRunnerFactory
{
    TaskRunner Create(RunnerOptions options);
}
