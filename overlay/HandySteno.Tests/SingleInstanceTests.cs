using HandySteno.Overlay;
using Xunit;

namespace HandySteno.Tests;

public sealed class SingleInstanceTests
{
    // A lock is owned by a thread, so each copy runs on a thread of its own, as two processes would.
    private static Task<T> OnOwnThread<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>();
        var thread = new Thread(() =>
        {
            try { done.SetResult(work()); }
            catch (Exception error) { done.SetException(error); }
        });
        thread.Start();
        return done.Task;
    }

    [Fact]
    public async Task SecondCopyWakesTheFirstAndLeaves()
    {
        var name = @"Local\HandySteno-test-" + Guid.NewGuid();
        var woken = new SemaphoreSlim(0);
        var release = new ManualResetEventSlim();
        var first = OnOwnThread(() =>
        {
            using var lockHeld = SingleInstance.Take(name, TimeSpan.Zero)!;
            lockHeld.OnSecondCopy(action => { if (action == LaunchAction.Show) woken.Release(); });
            release.Wait();
            return true;
        });
        await Task.Delay(200);
        Assert.Null(await OnOwnThread(() => SingleInstance.Take(name, TimeSpan.Zero)));
        Assert.True(await woken.WaitAsync(TimeSpan.FromSeconds(5)));
        release.Set();
        Assert.True(await first);
        var again = await OnOwnThread(() =>
        {
            using var next = SingleInstance.Take(name, TimeSpan.Zero);
            return next != null;
        });
        Assert.True(again);
    }

    [Theory]
    [InlineData((int)LaunchAction.Prepare)]
    [InlineData((int)LaunchAction.Records)]
    [InlineData((int)LaunchAction.Recent)]
    [InlineData((int)LaunchAction.Exit)]
    public async Task TaskbarCommandReachesRunningCopy(int command)
    {
        var action = (LaunchAction)command;
        var name = @"Local\HandySteno-test-" + Guid.NewGuid();
        var arrived = new TaskCompletionSource<LaunchAction>();
        using var ready = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var first = OnOwnThread(() =>
        {
            using var held = SingleInstance.Take(name, TimeSpan.Zero)!;
            held.OnSecondCopy(value => arrived.TrySetResult(value));
            ready.Set();
            release.Wait();
            return true;
        });
        ready.Wait();
        try
        {
            Assert.Null(await OnOwnThread(() => SingleInstance.Take(name, TimeSpan.Zero, action)));
            Assert.Equal(action, await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { release.Set(); await first; }
    }

    [Fact]
    public async Task AfterAnUpdateTheNewCopyWaitsForTheOldOne()
    {
        var name = @"Local\HandySteno-test-" + Guid.NewGuid();
        var taken = new ManualResetEventSlim();
        var old = OnOwnThread(() =>
        {
            using var held = SingleInstance.Take(name, TimeSpan.Zero)!;
            taken.Set();
            Thread.Sleep(300);
            return true;
        });
        taken.Wait();
        var fresh = await OnOwnThread(() =>
        {
            using var next = SingleInstance.Take(name, TimeSpan.FromSeconds(5));
            return next != null;
        });
        Assert.True(fresh);
        Assert.True(await old);
    }
}
