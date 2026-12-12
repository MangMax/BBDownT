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

    public void Reset(bool resumeOnly = false)
    {
        lock (gate)
            foreach (var index in deferred.Where(entry => resumeOnly
                ? entry.Value == DownloadPartStage.Paused
                : entry.Value != DownloadPartStage.Removed).Select(entry => entry.Key).ToArray())
                deferred.Remove(index);
    }

    // The next page may be writing the cache while the UI opens an earlier one.
    public (string Cid, string Path)? GetCompletedVideo(int index)
    {
        string[] paths;
        string cid;
        lock (gate)
        {
            var matches = completed.Where(entry => entry.Key.Index == index).Take(2).ToArray();
            if (matches.Length != 1)
                return null;

            cid = matches[0].Key.Cid;
            paths = matches[0].Value;
        }

        var videos = paths.Where(path => Path.IsPathFullyQualified(path)
            && Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (videos.Length != 1 || string.IsNullOrWhiteSpace(cid))
            return null;

        var relative = Path.GetRelativePath(workspace, videos[0]);
        if (!Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return null;

        return Program.IsUsableArtifact(videos[0]) ? (cid, videos[0]) : null;
    }

    // Only after the runner has stopped. Cancellation bypasses DownloadAsync's return value.
    public string[] GetStoppedOutputs(IEnumerable<int> remainingIndices)
    {
        var byIndex = completed.ToLookup(entry => entry.Key.Index, entry => entry.Value);
        var outputs = new List<string>();
        foreach (var index in remainingIndices)
        {
            // A changed playlist can leave more than one CID for the same index.
            var matches = byIndex[index];
            if (matches.Count() != 1 || matches.First() is not { Length: > 0 } paths || !paths.All(File.Exists))
                return [];

            outputs.AddRange(paths);
        }

        return outputs.ToArray();
    }

    internal string[]? GetCompletedOutputs(Page page)
    {
        var key = (page.index, page.cid);
        if (!completed.TryGetValue(key, out var paths))
            return null;

        if (paths.All(File.Exists))
            return paths;

        lock (gate) completed.Remove(key);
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
                    lock (gate) completed[(page.index, page.cid)] = task.SavePaths.Skip(start).ToArray();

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
