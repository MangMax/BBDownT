using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace BBDownT;

public enum DownloadPartStage { Waiting, Resolving, Extras, Video, Audio, Muxing, Retrying, Completed, Existing, Failed, Canceled, Skipped, Paused, Removed }

public sealed record DownloadPartProgress(int Index, string Title, DownloadPartStage Stage, double? Progress = null, string? Error = null)
{
    public long? DownloadedBytes { get; init; }
    public long? TotalBytes { get; init; }
    public double BytesPerSecond { get; init; }
}

public sealed class DownloadTask
{
    private readonly object stateLock = new();
    private long? taskStartTime;
    private int pagePosition;
    private int pageCount = 1;
    private DownloadPartProgress? currentPart;

    public DownloadTask(string aid, string url, long taskCreateTime)
        : this(Guid.NewGuid().ToString("N"), aid, url, taskCreateTime)
    {
    }

    internal DownloadTask(string taskId, string aid, string url, long taskCreateTime)
    {
        TaskId = taskId;
        Aid = aid;
        Url = url;
        TaskCreateTime = taskCreateTime;
    }

    public string TaskId { get; }
    public string Aid { get; private set; }
    public string Url { get; }
    public long TaskCreateTime { get; }

    internal static double CalculateDownloadSpeed(double totalDownloadedBytes, long startedAt, long finishedAt)
    {
        var elapsedSeconds = finishedAt - startedAt;
        return elapsedSeconds <= 0 ? 0 : totalDownloadedBytes / elapsedSeconds;
    }

    internal void SetMetadata(string? title, string? pic, long? videoPubTime)
    {
        lock (stateLock)
        {
            Title = title;
            Pic = pic;
            VideoPubTime = videoPubTime;
        }
    }

    internal void SetAid(string aid)
    {
        lock (stateLock)
        {
            Aid = aid;
        }
    }

    internal bool MatchesId(string id)
    {
        lock (stateLock)
        {
            return string.Equals(TaskId, id, StringComparison.Ordinal)
                || (!string.IsNullOrEmpty(Aid) && string.Equals(Aid, id, StringComparison.Ordinal));
        }
    }

    internal IProgress<double>? ProgressReporter { get; set; }

    internal Action<DownloadPartProgress>? PartReporter { get; set; }
    internal DownloadPartControl? PartControl { get; set; }

    internal void ReportStoppedPart(int index, string title, DownloadPartStage stage)
    {
        lock (stateLock)
        {
            var part = currentPart is { } current && current.Index == index && stage == DownloadPartStage.Paused
                ? current with { Stage = stage, BytesPerSecond = 0 }
                : new DownloadPartProgress(index, title, stage);
            ReportPart(part);
        }
    }

    internal void ReportFileBytes(long received, long? total)
    {
        lock (stateLock)
        {
            if (currentPart is { } part)
                ReportPart(part with { DownloadedBytes = received, TotalBytes = total });
        }
    }

    internal void ReportPart(DownloadPartProgress part)
    {
        lock (stateLock)
        {
            if (PartReporter is null) return;
            currentPart = part;
            PartReporter?.Invoke(part);
        }
    }

    internal void ReportStage(DownloadPartStage stage)
    {
        lock (stateLock)
        {
            if (currentPart is { } part)
                ReportPart(part with { Stage = stage, Progress = null, DownloadedBytes = null, TotalBytes = null, BytesPerSecond = 0 });
        }
    }

    internal void StartPage(int position, int count)
    {
        lock (stateLock)
        {
            pagePosition = position;
            pageCount = count;
            if (count > 1)
                ProgressReporter?.Report((double)position / count);
        }
    }

    internal void ReportProgress(double progress)
    {
        lock (stateLock)
        {
            Progress = ProgressBar.NormalizeProgress(progress);
            // Track completion can precede audio download, muxing and the next page.
            ProgressReporter?.Report((pagePosition + Progress * 0.95) / pageCount);
            if (currentPart is { Stage: DownloadPartStage.Video or DownloadPartStage.Audio } part
                && (int)((part.Progress ?? -1) * 100) != (int)(Progress * 100))
                ReportPart(part with { Progress = Progress });
        }
    }

    internal void ReportDownloadedBytes(long bytes, double bytesPerSecond)
    {
        lock (stateLock)
        {
            TotalDownloadedBytes += bytes;
            DownloadSpeed = bytesPerSecond;
            if (currentPart is { DownloadedBytes: not null } part)
                ReportPart(part with { BytesPerSecond = bytesPerSecond });
        }
    }

    internal void MarkStarted(long startedAt)
    {
        lock (stateLock)
        {
            taskStartTime = startedAt;
        }
    }

    internal void AddSavePath(string path)
    {
        lock (stateLock)
        {
            SavePaths.Add(path);
        }
    }

    internal void SetError(string error)
    {
        lock (stateLock)
        {
            Error = error;
        }
    }

    internal void Finish(long finishedAt, bool succeeded)
    {
        lock (stateLock)
        {
            TaskFinishTime = finishedAt;
            IsSuccessful = succeeded;
            if (succeeded)
            {
                Progress = 1f;
                DownloadSpeed = CalculateDownloadSpeed(TotalDownloadedBytes, taskStartTime ?? TaskCreateTime, finishedAt);
            }
        }
    }

    internal DownloadTask CreateSnapshot()
    {
        lock (stateLock)
        {
            return new DownloadTask(TaskId, Aid, Url, TaskCreateTime)
            {
                taskStartTime = taskStartTime,
                Title = Title,
                Pic = Pic,
                VideoPubTime = VideoPubTime,
                TaskFinishTime = TaskFinishTime,
                Progress = Progress,
                DownloadSpeed = DownloadSpeed,
                TotalDownloadedBytes = TotalDownloadedBytes,
                IsSuccessful = IsSuccessful,
                Error = Error,
                SavePaths = [.. SavePaths]
            };
        }
    }

    [JsonInclude]
    public string? Title = null;
    [JsonInclude]
    public string? Pic = null;
    [JsonInclude]
    public long? VideoPubTime = null;
    [JsonInclude]
    public long? TaskFinishTime = null;
    [JsonInclude]
    public double Progress = 0f;
    [JsonInclude]
    public double DownloadSpeed = 0f;
    [JsonInclude]
    public double TotalDownloadedBytes = 0f;
    [JsonInclude]
    public bool IsSuccessful = false;
    [JsonInclude]
    public string? Error = null;

    [JsonInclude]
    public List<string> SavePaths = new();
};
public record DownloadTaskCollection(
    List<DownloadTask> Pending,
    List<DownloadTask> Running,
    List<DownloadTask> Finished);
