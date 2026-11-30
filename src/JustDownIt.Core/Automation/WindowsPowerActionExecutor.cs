using System.Diagnostics;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;

namespace JustDownIt.Core.Automation;

public sealed class WindowsPowerActionExecutor : ISystemPowerActionExecutor
{
    public Task ExecuteAsync(PostCompletionAction action, CancellationToken ct = default)
    {
        if (action == PostCompletionAction.None || !OperatingSystem.IsWindows())
        {
            return Task.CompletedTask;
        }

        var args = action switch
        {
            PostCompletionAction.Shutdown => "/s /t 0",
            PostCompletionAction.Hibernate => "/h",
            _ => null
        };

        if (args is null)
        {
            return Task.CompletedTask;
        }

        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "shutdown.exe",
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true
        });

        return Task.CompletedTask;
    }
}
