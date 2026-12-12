using BBDownT.Core;

namespace BBDownT.Tests;

public class DownloadSlotGateTests
{
    [Fact]
    public async Task ConcurrentDownloads_KeepSeparateCredentialsAcrossAwaits()
    {
        var original = (Config.COOKIE, Config.TOKEN, Config.COOKIE_IS_INTL);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<(string, string, bool)> ReadAsync(string cookie, string token, bool international)
        {
            Config.IsolateDownloadCredentials();
            Config.COOKIE = cookie;
            Config.TOKEN = token;
            Config.COOKIE_IS_INTL = international;
            await ready.Task;
            return (Config.COOKIE, Config.TOKEN, Config.COOKIE_IS_INTL);
        }

        var signedIn = ReadAsync("first", "token", true);
        var anonymous = ReadAsync("", "", false);
        ready.SetResult();

        Assert.Equal(("first", "token", true), await signedIn);
        Assert.Equal(("", "", false), await anonymous);
        Assert.Equal(original, (Config.COOKIE, Config.TOKEN, Config.COOKIE_IS_INTL));
    }

    [Fact]
    public async Task Acquire_GrantsUpToMaxConcurrency()
    {
        var gate = new DownloadSlotGate(2);
        var first = await gate.AcquireAsync(null, CancellationToken.None);
        var second = await gate.AcquireAsync(null, CancellationToken.None);
        var third = gate.AcquireAsync(null, CancellationToken.None);

        await Task.Delay(100);
        Assert.False(third.IsCompleted);

        first.Dispose();
        using var thirdSlot = await third;
        var fourth = gate.AcquireAsync(null, CancellationToken.None);
        await Task.Delay(100);
        Assert.False(fourth.IsCompleted);
        second.Dispose();
        using var fourthSlot = await fourth;
    }

    [Fact]
    public async Task QueuePosition_ReportsOrderAndClearsOnGrant()
    {
        var gate = new DownloadSlotGate(1);
        using var first = await gate.AcquireAsync(null, CancellationToken.None);
        var positions2 = new List<int?>();
        var positions3 = new List<int?>();
        var second = gate.AcquireAsync(p => positions2.Add(p), CancellationToken.None);
        var third = gate.AcquireAsync(p => positions3.Add(p), CancellationToken.None);

        await Task.Delay(100);
        Assert.Equal([1], positions2);
        Assert.Equal([2], positions3);

        first.Dispose();
        using var secondSlot = await second;
        Assert.Equal([1, null], positions2);
        Assert.Equal([2, 1], positions3);

        secondSlot.Dispose();
        using var thirdSlot = await third;
        Assert.Equal([2, 1, null], positions3);
    }

    [Fact]
    public async Task Cancellation_RemovesWaiterAndRepositionsOthers()
    {
        var gate = new DownloadSlotGate(1);
        using var first = await gate.AcquireAsync(null, CancellationToken.None);
        using var cts = new CancellationTokenSource();
        var positions3 = new List<int?>();
        var second = gate.AcquireAsync(null, cts.Token);
        var third = gate.AcquireAsync(p => positions3.Add(p), CancellationToken.None);
        await Task.Delay(100);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        await Task.Delay(100);
        Assert.Equal([2, 1], positions3);
    }

    [Fact]
    public async Task Resize_GrantsWaitingTasksWhenIncreased()
    {
        var gate = new DownloadSlotGate(1);
        using var first = await gate.AcquireAsync(null, CancellationToken.None);
        var second = gate.AcquireAsync(null, CancellationToken.None);
        await Task.Delay(100);
        Assert.False(second.IsCompleted);

        gate.MaxConcurrency = 2;
        using var secondSlot = await second;
    }

    [Fact]
    public async Task Resize_BlocksNewGrantsWhenDecreased()
    {
        var gate = new DownloadSlotGate(2);
        var first = await gate.AcquireAsync(null, CancellationToken.None);
        gate.MaxConcurrency = 1;
        first.Dispose();
        // 槽位释放后仍受新上限约束：已腾出一个，但上限为 1，无人在跑，应能进一个.
        using var second = await gate.AcquireAsync(null, CancellationToken.None);
        var third = gate.AcquireAsync(null, CancellationToken.None);
        await Task.Delay(100);
        Assert.False(third.IsCompleted);
    }
}
