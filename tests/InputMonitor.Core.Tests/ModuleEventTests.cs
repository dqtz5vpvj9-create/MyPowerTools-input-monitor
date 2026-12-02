using InputMonitor.MyPowerTools;
using MyPowerTools.Abstractions;
using System.Text.Json.Nodes;

namespace InputMonitor.Core.Tests;

public class ModuleEventTests
{
    [Fact]
    public async Task Subscribers_receive_changes_independently_and_disposal_releases_idle_reads()
    {
        var root = Directory.CreateTempSubdirectory("input-monitor-events-");
        var module = new InputMonitorModule();
        try
        {
            await module.InitializeAsync(new ModuleContext("test", "1", module.Id, module.Id,
                root.FullName, root.FullName, root.FullName, "test", []), default);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await using var first = module.SubscribeEventsAsync(new(0), deadline.Token).GetAsyncEnumerator();
            await using var second = module.SubscribeEventsAsync(new(0), deadline.Token).GetAsyncEnumerator();
            var a = first.MoveNextAsync().AsTask();
            var b = second.MoveNextAsync().AsTask();
            await module.ExecuteCommandAsync(new CommandRequest("test", "input-monitor.pause",
                new JsonObject { ["paused"] = true }), default);
            Assert.True(await a);
            Assert.True(await b);
            Assert.Equal(first.Current.Seq, second.Current.Seq);
            Assert.Equal("stats.changed", first.Current.Type);
            var waiting = first.MoveNextAsync().AsTask();
            await module.DisposeAsync(default);
            Assert.False(await waiting);
        }
        finally
        {
            await module.DisposeAsync(default);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            root.Delete(true);
        }
    }
}
