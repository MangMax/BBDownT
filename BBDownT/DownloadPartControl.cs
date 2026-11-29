using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static BBDownT.Core.Entity.Entity;

namespace BBDownT;

public sealed class DownloadPartControl(string workspace)
{
    private readonly object gate = new();
    private readonly Dictionary<int, DownloadPartStage> deferred = new();
    private readonly Dictionary<(int Index, string Cid), string[]> completed = new();
    private int? activeIndex;
    private CancellationTokenSource? active;
    private DownloadPartStage activeStop;

    public bool HasPausedParts
    {
        get { lock (gate) return deferred.ContainsValue(DownloadPartStage.Paused); }
    }

    public DownloadPartStage? GetState(int index)
    {
        lock (gate) return deferred.TryGetValue(index, out var stage) ? stage : null;
    }

    public void SetState(int index, DownloadPartStage? stage)
    {
        lock (gate)
        {
            deferred[index] = stage ?? DownloadPartStage.Waiting;

            if (activeIndex == index && stage is not null)
            {
                activeStop = stage.Value;
                active?.Cancel();
            }
        }
    }

    public void Reset()
    {
        lock (gate)
            foreach (var index in deferred.Where(entry => entry.Value != DownloadPartStage.Removed).Select(entry => entry.Key).ToArray())
                deferred.Remove(index);
    }

    internal string[]? GetCompletedOutputs(Page page)
    {
        var key = (page.index, page.cid);
        if (!completed.TryGetValue(key, out var paths))
            return null;

        if (paths.All(File.Exists))
            return paths;

        completed.Remove(key);
        return null;
    }

    internal async Task<DownloadPageOutcome> RunAsync(Page page, MyOption option, DownloadTask task,
        Func<MyOption, Task<DownloadPageOutcome>> download)
    {
        if (GetCompletedOutputs(page) is { } existing)
        {
            foreach (var path in existing)
                task.AddSavePath(path);
            return DownloadPageOutcome.AlreadyExists;
        }

        var directory = Path.Combine(workspace, page.index.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(option.CancellationToken);
        DownloadPartStage? stopped;
        lock (gate)
        {
            stopped = deferred.TryGetValue(page.index, out var stage) ? stage : null;
            if (stopped is null or DownloadPartStage.Waiting)
            {
                stopped = null;
                deferred.Remove(page.index);
                activeIndex = page.index;
                active = cancellation;
            }
        }

        if (stopped is null)
        {
            try
            {
                var start = task.SavePaths.Count;
                var result = await download(option.ForDownloadPart(directory, cancellation.Token));
                if (result is DownloadPageOutcome.Completed or DownloadPageOutcome.AlreadyExists or DownloadPageOutcome.ExclusiveArtifact
                    && task.SavePaths.Count > start)
                    completed[(page.index, page.cid)] = task.SavePaths.Skip(start).ToArray();

                lock (gate) deferred.Remove(page.index);
                return result;
            }
            catch (OperationCanceledException) when (!option.CancellationToken.IsCancellationRequested && cancellation.IsCancellationRequested)
            {
                lock (gate)
                    stopped = activeStop;
            }
            finally
            {
                lock (gate)
                {
                    active = null;
                    activeIndex = null;
                    activeStop = DownloadPartStage.Waiting;
                }
            }
        }

        if (stopped is DownloadPartStage.Canceled or DownloadPartStage.Removed)
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (DirectoryNotFoundException) { }
        }

        task.ReportStoppedPart(page.index, page.title, stopped.Value);
        return DownloadPageOutcome.Deferred;
    }
}
