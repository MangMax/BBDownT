using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BBDownT.Core;

/// <summary>
/// 可动态调整并发数的下载槽位门禁.
/// </summary>
/// <remarks>
/// 每个等待中的调用都会收到 1 起的排队位次回调；拿到槽位时回调 <c>null</c>.
/// 位次与授权通知都在锁外派发，回调里可以安全地再次与门禁交互.
/// </remarks>
public sealed class DownloadSlotGate
{
    private readonly object sync = new();
    private readonly LinkedList<Waiter> waiters = new();
    private int running;
    private int maxConcurrency;

    public DownloadSlotGate(int maxConcurrency = 1)
        => this.maxConcurrency = Math.Max(1, maxConcurrency);

    /// <summary>
    /// 最大并发下载数，调小立即生效于后续调度，进行中的任务不受影响.
    /// </summary>
    public int MaxConcurrency
    {
        get { lock (sync) return maxConcurrency; }
        set
        {
            List<Waiter>? granted = null;
            List<Waiter>? repositioned = null;
            lock (sync)
            {
                maxConcurrency = Math.Max(1, value);
                granted = Pump();
                repositioned = NotifyPositions();
            }

            Dispatch(granted, repositioned);
        }
    }

    /// <summary>
    /// 等待一个下载槽位. 取消时从队列移除并通知后续等待者新的位次.
    /// </summary>
    public async Task<IDisposable> AcquireAsync(Action<int?>? positionChanged, CancellationToken cancellationToken)
    {
        var waiter = new Waiter(positionChanged);
        List<Waiter>? granted;
        List<Waiter>? repositioned;
        lock (sync)
        {
            waiter.Node = waiters.AddLast(waiter);
            if (cancellationToken.CanBeCanceled)
            {
                waiter.Registration = cancellationToken.Register(() =>
                {
                    List<Waiter>? repositionedByCancel = null;
                    lock (sync)
                    {
                        if (waiter.Node is not null)
                        {
                            waiters.Remove(waiter.Node);
                            waiter.Node = null;
                            waiter.TryCancel();
                            repositionedByCancel = NotifyPositions();
                        }
                    }

                    Dispatch(null, repositionedByCancel);
                });
            }

            granted = Pump();
            repositioned = NotifyPositions();
        }

        Dispatch(granted, repositioned);
        await waiter.Task.ConfigureAwait(false);
        return new Slot(this);
    }

    private List<Waiter>? Pump()
    {
        List<Waiter>? granted = null;
        while (running < maxConcurrency && waiters.First is { } first)
        {
            waiters.RemoveFirst();
            var waiter = first.Value;
            waiter.Node = null;
            running++;
            (granted ??= []).Add(waiter);
        }

        return granted;
    }

    private List<Waiter>? NotifyPositions()
    {
        List<Waiter>? changed = null;
        var position = 1;
        for (var node = waiters.First; node is not null; node = node.Next, position++)
        {
            if (node.Value.Position != position)
            {
                node.Value.Position = position;
                (changed ??= []).Add(node.Value);
            }
        }

        return changed;
    }

    private static void Dispatch(List<Waiter>? granted, List<Waiter>? repositioned)
    {
        if (repositioned is not null)
        {
            foreach (var waiter in repositioned)
                waiter.NotifyPosition();
        }

        if (granted is not null)
        {
            foreach (var waiter in granted)
                waiter.Grant();
        }
    }

    private void Release()
    {
        List<Waiter>? granted;
        List<Waiter>? repositioned;
        lock (sync)
        {
            running--;
            granted = Pump();
            repositioned = NotifyPositions();
        }

        Dispatch(granted, repositioned);
    }

    private sealed class Waiter(Action<int?>? positionChanged)
    {
        private readonly TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public LinkedListNode<Waiter>? Node { get; set; }
        public CancellationTokenRegistration Registration { get; set; }
        public int Position { get; set; }
        public Task Task => tcs.Task;

        public void NotifyPosition() => positionChanged?.Invoke(Position);

        public void Grant()
        {
            // 在锁外注销取消回调：回调里需要拿同一把锁，持锁等待回调结束会死锁.
            Registration.Dispose();
            positionChanged?.Invoke(null);
            tcs.TrySetResult();
        }

        public void TryCancel() => tcs.TrySetCanceled();
    }

    private sealed class Slot(DownloadSlotGate gate) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
                gate.Release();
        }
    }
}
