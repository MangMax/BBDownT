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

    /// <summary>
    /// 本次下载的分P总数（1 起）。大于 1 时分P索引才有区分意义，界面据此为
    /// 单分P字节行加上「P{n}」前缀，避免与整批进度同屏混淆.
    /// </summary>
    public int PageCount { get; init; }

    public DownloadPartProgress OnTaskPaused() => Stage switch
    {
        DownloadPartStage.Waiting when DownloadedBytes is not > 0 => this,
        DownloadPartStage.Completed or DownloadPartStage.Existing or DownloadPartStage.Failed
            or DownloadPartStage.Canceled or DownloadPartStage.Removed or DownloadPartStage.Skipped => this,
        _ => this with { Stage = DownloadPartStage.Paused, BytesPerSecond = 0 },
    };
}

public sealed class DownloadTask
{
    private readonly object stateLock = new();
    private long? taskStartTime;
    private int pagePosition;
    private int pageCount = 1;
    private DownloadPartProgress? currentPart;
    private long compositionVideoBytes;
    private long compositionAudioBytes;
    private long exactVideoBytes;
    private long exactAudioBytes;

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
                ? current with
                {
                    Stage = stage,
                    BytesPerSecond = 0,
                    // A pause freezes the frame: an indeterminate active stage
                    // (muxing after the download finished) pins to full progress
                    // instead of dropping to zero on the paused row.
                    Progress = current.Progress ?? (current is { DownloadedBytes: { } done, TotalBytes: { } all }
                        && all > 0 && done >= all ? 1 : null),
                }
                : new DownloadPartProgress(index, title, stage);
            ReportPart(part);
        }
    }

    internal void ReportFileBytes(long received, long? total)
    {
        lock (stateLock)
        {
            if (currentPart is { } part)
            {
                if (part.Stage == DownloadPartStage.Video && total is { } videoTotal)
                    exactVideoBytes = videoTotal;
                else if (part.Stage == DownloadPartStage.Audio && total is { } audioTotal)
                    exactAudioBytes = audioTotal;

                if (compositionVideoBytes + compositionAudioBytes <= 0
                    || part.Stage is not (DownloadPartStage.Video or DownloadPartStage.Audio))
                {
                    ReportPart(part with { DownloadedBytes = received, TotalBytes = total });
                    return;
                }

                var (videoTotal2, audioTotal2) = TrackTotals;
                var aggregateTotal = videoTotal2 + audioTotal2;
                var cumulative = part.Stage == DownloadPartStage.Video
                    ? received
                    : (exactVideoBytes > 0 ? exactVideoBytes : compositionVideoBytes) + received;
                ReportPart(part with
                {
                    DownloadedBytes = cumulative,
                    TotalBytes = aggregateTotal > 0 ? aggregateTotal : total,
                });
            }
        }
    }

    internal void ReportPart(DownloadPartProgress part)
    {
        lock (stateLock)
        {
            if (PartReporter is null) return;
            if (part.PageCount < pageCount)
                part = part with { PageCount = pageCount };
            currentPart = part;
            PartReporter?.Invoke(part);
        }
    }

    internal void ReportStage(DownloadPartStage stage)
    {
        lock (stateLock)
        {
            if (currentPart is { } part)
            {
                // Bytes already pulled for this part stay visible through track
                // switches and muxing: blanking them made a mux-time pause read
                // as if nothing had been downloaded.
                var update = part with { Stage = stage, Progress = null, BytesPerSecond = 0 };
                var (videoTotal, audioTotal) = TrackTotals;
                var total = videoTotal + audioTotal;
                if (total > 0 && stage is DownloadPartStage.Video or DownloadPartStage.Audio)
                {
                    // Bytes carry over untouched: at a track switch they already
                    // equal the finished track's cumulative bytes, and on resume
                    // they mark the exact pause point the download continues from.
                    update = update with
                    {
                        Progress = part.Progress,
                        TotalBytes = total,
                    };
                }
                else if (total > 0 && stage is DownloadPartStage.Muxing)
                {
                    // By the time muxing starts the download is done: a full bar
                    // reads as "waiting to be remuxed" and, more importantly,
                    // pausing here no longer presents an empty zeroed row.
                    update = update with { Progress = 1, DownloadedBytes = total, TotalBytes = total };
                }

                ReportPart(update);
            }
        }
    }

    /// <summary>
    /// 分P音轨/视频轨的预估大小（字节），由 API 带宽与时长折算。
    /// 有了它，分P进度可以按两条轨的字节权重连续推进，不再在换轨时清零回跳。
    /// </summary>
    internal void ReportTrackComposition(long videoBytes, long audioBytes)
    {
        lock (stateLock)
        {
            compositionVideoBytes = videoBytes;
            compositionAudioBytes = audioBytes;
            exactVideoBytes = 0;
            exactAudioBytes = 0;
        }
    }

    private (long VideoTotal, long AudioTotal) TrackTotals
    {
        get
        {
            var video = exactVideoBytes > 0 ? exactVideoBytes : compositionVideoBytes;
            var audio = exactAudioBytes > 0 ? exactAudioBytes : compositionAudioBytes;
            return (video, audio);
        }
    }

    private double? AggregateProgress(DownloadPartProgress part, double? trackFraction)
    {
        if (compositionVideoBytes <= 0 && compositionAudioBytes <= 0)
            return trackFraction;
        if (part.Stage is not (DownloadPartStage.Video or DownloadPartStage.Audio))
            return trackFraction;

        var (videoTotal, audioTotal) = TrackTotals;
        var total = videoTotal + audioTotal;
        if (total <= 0)
            return trackFraction;

        var fraction = trackFraction ?? 0;
        return part.Stage == DownloadPartStage.Video
            ? fraction * videoTotal / total
            : (videoTotal + fraction * audioTotal) / total;
    }

    internal void StartPage(int position, int count)
    {
        lock (stateLock)
        {
            pagePosition = position;
            pageCount = count;
            compositionVideoBytes = 0;
            compositionAudioBytes = 0;
            exactVideoBytes = 0;
            exactAudioBytes = 0;
            if (count > 1)
                ProgressReporter?.Report((double)position / count);
        }
    }

    internal void ReportProgress(double progress)
    {
        lock (stateLock)
        {
            Progress = ProgressBar.NormalizeProgress(progress);
            var taskFraction = Progress;
            if (currentPart is { Stage: DownloadPartStage.Video or DownloadPartStage.Audio } part
                && AggregateProgress(part, Progress) is { } aggregate)
            {
                taskFraction = aggregate;
                if ((int)((part.Progress ?? -1) * 100) != (int)(aggregate * 100))
                    ReportPart(part with { Progress = aggregate });
            }

            // 字节加权的分P进度直接计入整批位置，不再额外预留混流份额：
            // 界面侧以字节口径为唯一可信进度，系数压缩会让大字百分比与
            // 字节行比例同屏互斥（86% vs 91%），破坏所有数字的可信度.
            ProgressReporter?.Report((pagePosition + taskFraction) / pageCount);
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
