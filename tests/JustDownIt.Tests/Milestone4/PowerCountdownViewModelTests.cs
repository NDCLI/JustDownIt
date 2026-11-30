using System.Threading;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.ViewModels;
using Xunit;

namespace JustDownIt.Tests.Milestone4;

public sealed class PowerCountdownViewModelTests
{
    private sealed class FakePowerExecutor : ISystemPowerActionExecutor
    {
        public PostCompletionAction? ExecutedAction { get; private set; }
        public Task ExecuteAsync(PostCompletionAction action, CancellationToken ct = default)
        {
            ExecutedAction = action;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Countdown_ExecutesOnZeroAndCanBeCanceled()
    {
        var executor1 = new FakePowerExecutor();
        var vm1 = new PowerCountdownViewModel(executor1);
        vm1.Initialize(PostCompletionAction.Shutdown, initialSeconds: 3);

        await vm1.TickAsync();
        Assert.Equal(2, vm1.SecondsRemaining);
        Assert.False(vm1.WasExecuted);

        await vm1.TickAsync();
        Assert.Equal(1, vm1.SecondsRemaining);

        await vm1.TickAsync();
        Assert.Equal(0, vm1.SecondsRemaining);
        Assert.True(vm1.WasExecuted);
        Assert.Equal(PostCompletionAction.Shutdown, executor1.ExecutedAction);

        // Cancel flow prevents execution
        var executor2 = new FakePowerExecutor();
        var vm2 = new PowerCountdownViewModel(executor2);
        vm2.Initialize(PostCompletionAction.Hibernate, initialSeconds: 2);
        vm2.CancelCommand.Execute(null);
        await vm2.TickAsync();
        await vm2.TickAsync();

        Assert.True(vm2.WasCanceled);
        Assert.False(vm2.WasExecuted);
        Assert.Null(executor2.ExecutedAction);
    }
}
