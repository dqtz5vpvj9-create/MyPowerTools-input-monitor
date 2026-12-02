using System.Text.Json.Nodes;
using InputMonitor.Surface.ViewModels;
using MyPowerTools.Abstractions;
using MyPowerTools.AvaloniaSdk;

namespace InputMonitor.Core.Tests;

public class RouteLivenessTests
{
    [Fact]
    public async Task Obsolete_response_and_disposal_release_refresh_waits_even_if_backend_ignores_cancellation()
    {
        var reads = new List<TaskCompletionSource<CommandExecutionResult>>();
        var dates = new List<string>();
        var tokens = new List<CancellationToken>();
        Task<CommandExecutionResult> Read(string id, JsonObject? args, CancellationToken token)
        {
            dates.Add(args!["day"]!.GetValue<string>());
            tokens.Add(token);
            var completion = new TaskCompletionSource<CommandExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            reads.Add(completion);
            return completion.Task;
        }
        var context = new MptAvaloniaSurfaceContext("input-monitor", "home", "", "light", Read,
            (_, _, _) => Task.CompletedTask, new NullServiceUnitClient("input-monitor"), _ => { });
        using var first = new InputMonitorViewModel(context, () => new DateTime(2026, 11, 4));
        var initial = first.InitializeAsync();
        first.SelectedDate = new DateTime(2026, 11, 3);
        await initial.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(tokens[0].IsCancellationRequested);
        Assert.True(SpinWait.SpinUntil(() => reads.Count == 2, TimeSpan.FromSeconds(3)));
        Assert.Equal(new[] { "2026-11-04", "2026-11-03" }, dates);
        reads[0].SetResult(new CommandExecutionResult("", "", "failed", false, "stale"));
        await initial.WaitAsync(TimeSpan.FromSeconds(3));
        first.Dispose();
        Assert.True(tokens[1].IsCancellationRequested);
        await first.InitializeAsync();
        Assert.Equal(2, reads.Count);

        using var reopened = new InputMonitorViewModel(context);
        var current = reopened.InitializeAsync();
        Assert.False(tokens[2].IsCancellationRequested);
        reopened.Dispose();
        await current.WaitAsync(TimeSpan.FromSeconds(3));
    }
}
