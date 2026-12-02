using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using InputMonitor.MyPowerTools;

namespace InputMonitor.Core.Tests;

public sealed class CaptureLivenessTests
{
    [Fact]
    public void Desktop_change_recovers_partial_registration_and_loop_exit_allows_a_clean_restart()
    {
        if (!OperatingSystem.IsWindows()) return;
        var removed = new ConcurrentBag<nint>();
        int calls = 0;
        using var capture = new WindowsInputCapture((_, _, _) =>
        {
            var attempt = Interlocked.Increment(ref calls);
            return attempt == 2 ? 0 : attempt;
        }, removed.Add);
        capture.Start();
        Assert.True(capture.HookInstallFailed);
        Assert.False(capture.IsRunning);
        capture.RequestReattach();
        InputMonitor.Core.IInputCapture status = capture;
        Assert.True(SpinWait.SpinUntil(() => status.IsRunning, TimeSpan.FromSeconds(3)));
        Assert.Contains((nint)1, removed);

        var thread = (Thread)typeof(WindowsInputCapture).GetField("_thread",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(capture)!;
        var threadId = (uint)typeof(WindowsInputCapture).GetField("_threadId",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(capture)!;
        Assert.True(PostThreadMessage(threadId, 0x0012, 0, 0));
        Assert.True(thread.Join(TimeSpan.FromSeconds(3)));
        Assert.False(capture.IsRunning);
        capture.Start();
        Assert.True(capture.IsRunning);
        capture.Stop();
        Assert.False(capture.IsRunning);
        Assert.Equal(calls - 1, removed.Count);
    }

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint threadId, uint message, nint wParam, nint lParam);
}
