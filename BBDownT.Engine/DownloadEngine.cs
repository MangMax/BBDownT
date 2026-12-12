using BBDownT.Core;

namespace BBDownT;

public sealed record DownloadRequest(string Url, string OutputDirectory, string FFmpegPath)
{
    public DownloadNamingProfile NamingProfile { get; init; } = DownloadNamingProfile.Legacy;
    public string? CollectionTitle { get; init; }
    public string? CollectionId { get; init; }
    public int? CollectionIndex { get; init; }
    public bool IsMovie { get; init; }
    public string UserAgent { get; init; } = "";
    public string Cookie { get; init; } = "";
    public string AccessToken { get; init; } = "";
    public string? Encoding { get; init; }
    public string? RequiredQuality { get; init; }
    public string? Pages { get; init; }
    public string? WorkingDirectory { get; init; }
    public Action<DownloadPartProgress>? PartProgress { get; init; }
    public DownloadPartControl? PartControl { get; init; }
    public DownloadKind Kind { get; init; }
    public bool IncludeDanmaku { get; init; }
    public bool SkipAiSubtitles { get; init; } = true;

    /// <summary>
    /// 排队位次变化回调；拿到下载槽位时回调 <c>null</c>.
    /// </summary>
    public Action<int?>? QueuePositionChanged { get; init; }
}

public enum DownloadKind
{
    Video,
    Audio,
    Cover,
    Danmaku,
    Subtitles
}

public sealed class DownloadEngine(string stateDirectory)
{
    private static readonly DownloadSlotGate Gate = new(2);
    private readonly OutputOwnership outputOwnership = new(Path.Combine(stateDirectory, OutputOwnership.FileName));
    private readonly string coverCacheDirectory = Path.Combine(stateDirectory, "Covers");

    /// <summary>
    /// 全局最大同时下载数. 进程内所有引擎实例共用一组槽位.
    /// </summary>
    public static int MaxConcurrentDownloads
    {
        get => Gate.MaxConcurrency;
        set => Gate.MaxConcurrency = value;
    }

    public Uri? FindCachedCover(string videoId, string partId)
    {
        var path = DownloadCoverCache.GetPath(coverCacheDirectory, videoId, partId);
        return File.Exists(path) ? new Uri(path) : null;
    }

    public Task CacheCoverAsync(string videoId, string partId, Uri cover, CancellationToken cancellationToken)
        => DownloadCoverCache.SaveAsync(DownloadCoverCache.GetPath(coverCacheDirectory, videoId, partId), cover.AbsoluteUri, cancellationToken);

    public async Task<IReadOnlyList<string>> DownloadAsync(
        DownloadRequest request, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        using var slot = await Gate.AcquireAsync(request.QueuePositionChanged, cancellationToken).ConfigureAwait(false);
        Config.IsolateDownloadCredentials();
        Directory.CreateDirectory(stateDirectory);
        var task = new DownloadTask("", request.Url, DateTimeOffset.UtcNow.ToUnixTimeSeconds())
        {
            PartReporter = request.PartProgress,
            PartControl = request.PartControl,
            ProgressReporter = progress
        };
        var option = new MyOption
        {
            Naming = request.NamingProfile is DownloadNamingProfile.Standard or DownloadNamingProfile.Creator or DownloadNamingProfile.MediaLibrary
                ? new(request.NamingProfile, request.CollectionTitle, request.CollectionId, request.CollectionIndex, request.IsMovie)
                : null,
            Url = request.Url,
            WorkDir = request.OutputDirectory,
            TemporaryWorkDir = request.WorkingDirectory,
            FFmpegPath = Path.GetFullPath(request.FFmpegPath),
            Cookie = request.Cookie,
            AccessToken = request.AccessToken,
            UserAgent = request.UserAgent,
            UseHostCredentials = true,
            OutputOwnership = outputOwnership,
            CoverCacheDirectory = coverCacheDirectory,
            EncodingPriority = request.Encoding,
            RequiredQuality = request.RequiredQuality,
            SelectPage = request.Pages ?? "",
            SelectPageSpecified = request.Pages is not null,
            DownloadDanmaku = request.IncludeDanmaku,
            SkipAi = request.SkipAiSubtitles,
            AudioOnly = request.Kind == DownloadKind.Audio,
            CoverOnly = request.Kind == DownloadKind.Cover,
            DanmakuOnly = request.Kind == DownloadKind.Danmaku,
            SubOnly = request.Kind == DownloadKind.Subtitles,
            ForceHttp = false,
            CancellationToken = cancellationToken
        };
        if (option.Naming is null && request.RequiredQuality is { } quality)
        {
            var suffix = $" [q{quality} <videoCodecs>]";
            option.FilePattern = Program.SinglePageDefaultSavePath + suffix;
            option.MultiFilePattern = Program.MultiPageDefaultSavePath + suffix;
        }

        await Program.ExecuteWorkAsync(option, task).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(1);
        return task.SavePaths.AsReadOnly();
    }
}
