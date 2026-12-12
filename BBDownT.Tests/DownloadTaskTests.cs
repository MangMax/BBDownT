namespace BBDownT.Tests;

public class DownloadTaskTests
{
    [Theory]
    [InlineData(DownloadPartStage.Waiting, null, DownloadPartStage.Waiting)]
    [InlineData(DownloadPartStage.Waiting, 0L, DownloadPartStage.Waiting)]
    [InlineData(DownloadPartStage.Waiting, 12L, DownloadPartStage.Paused)]
    [InlineData(DownloadPartStage.Resolving, 0L, DownloadPartStage.Paused)]
    [InlineData(DownloadPartStage.Video, 42L, DownloadPartStage.Paused)]
    [InlineData(DownloadPartStage.Muxing, 100L, DownloadPartStage.Paused)]
    [InlineData(DownloadPartStage.Completed, 100L, DownloadPartStage.Completed)]
    [InlineData(DownloadPartStage.Canceled, 0L, DownloadPartStage.Canceled)]
    public void PauseKeepsUnstartedPartsWaiting(DownloadPartStage stage, long? bytes, DownloadPartStage expected)
    {
        var part = new DownloadPartProgress(1, "part", stage)
        {
            DownloadedBytes = bytes,
            TotalBytes = 100,
            BytesPerSecond = stage == DownloadPartStage.Video ? 20 : 0,
        };
        var snapshot = part.OnTaskPaused();
        Assert.Equal(expected, snapshot.Stage);
        Assert.Equal(bytes, snapshot.DownloadedBytes);
        Assert.Equal(100, snapshot.TotalBytes);
        Assert.Equal(0, snapshot.BytesPerSecond);
    }

    [Fact]
    public void ResumeSkipsCanceledPartsUntilExplicitRetry()
    {
        var control = new DownloadPartControl(Path.GetTempPath());
        control.SetState(1, DownloadPartStage.Paused);
        control.SetState(2, DownloadPartStage.Canceled);
        control.SetState(3, DownloadPartStage.Removed);

        control.Reset(resumeOnly: true);
        Assert.Null(control.GetState(1));
        Assert.Equal(DownloadPartStage.Canceled, control.GetState(2));
        Assert.Equal(DownloadPartStage.Removed, control.GetState(3));

        control.Reset();
        Assert.Null(control.GetState(2));
        Assert.Equal(DownloadPartStage.Removed, control.GetState(3));
    }

    [Theory]
    [InlineData(1024, 100, 100, 0)]
    [InlineData(1024, 101, 100, 0)]
    [InlineData(2048, 100, 102, 1024)]
    public void CalculateDownloadSpeed_AlwaysReturnsFiniteRate(
        double downloadedBytes,
        long startedAt,
        long finishedAt,
        double expected)
    {
        var speed = DownloadTask.CalculateDownloadSpeed(downloadedBytes, startedAt, finishedAt);

        Assert.Equal(expected, speed);
        Assert.True(double.IsFinite(speed));
    }

    private static List<DownloadPartProgress> Track(DownloadTask task)
    {
        var reports = new List<DownloadPartProgress>();
        task.PartReporter = reports.Add;
        return reports;
    }

    [Fact]
    public void TrackSwitch_AggregatesProgressWithoutSnappingBack()
    {
        var task = new DownloadTask("1", "url", 0);
        var reports = Track(task);
        task.ReportPart(new(1, "p1", DownloadPartStage.Waiting));
        task.ReportTrackComposition(videoBytes: 800, audioBytes: 200);

        task.ReportStage(DownloadPartStage.Video);
        task.ReportProgress(0.5);
        task.ReportProgress(1.0);
        task.ReportStage(DownloadPartStage.Audio);
        task.ReportProgress(0.0);
        task.ReportProgress(0.5);

        var fractions = reports.Where(r => r.Progress is not null).Select(r => r.Progress!.Value).ToArray();
        // Video mid ~40% of the part total, video end 80%, audio start stays
        // at 80% instead of dropping to zero, audio end lands at 90%.
        Assert.Contains(0.4, fractions.Select(v => Math.Round(v, 2)));
        Assert.Contains(0.8, fractions.Select(v => Math.Round(v, 2)));
        Assert.Contains(0.9, fractions.Select(v => Math.Round(v, 2)));
        for (var index = 1; index < fractions.Length; index++)
            Assert.True(fractions[index] >= fractions[index - 1] - 0.001,
                $"progress regressed at {index}: {fractions[index - 1]:F3} -> {fractions[index]:F3}");
    }

    [Fact]
    public void TrackSwitch_SeedsCumulativeBytesAcrossTracks()
    {
        var task = new DownloadTask("1", "url", 0);
        var reports = Track(task);
        task.ReportPart(new(1, "p1", DownloadPartStage.Waiting));
        task.ReportTrackComposition(videoBytes: 800, audioBytes: 200);

        task.ReportStage(DownloadPartStage.Video);
        task.ReportFileBytes(800, 800);
        task.ReportStage(DownloadPartStage.Audio);

        var audioEntry = reports.Last(r => r.Stage == DownloadPartStage.Audio);
        Assert.Equal(800, audioEntry.DownloadedBytes);
        Assert.Equal(1000, audioEntry.TotalBytes);
    }

    [Fact]
    public void Muxing_PresentsFinishedBytesAndPausesAtFullProgress()
    {
        var task = new DownloadTask("1", "url", 0);
        var reports = Track(task);
        task.ReportPart(new(1, "p1", DownloadPartStage.Waiting));
        task.ReportTrackComposition(videoBytes: 800, audioBytes: 200);

        task.ReportStage(DownloadPartStage.Video);
        task.ReportFileBytes(800, 800);
        task.ReportStage(DownloadPartStage.Audio);
        task.ReportFileBytes(200, 200);
        task.ReportStage(DownloadPartStage.Muxing);

        var muxing = reports.Last(r => r.Stage == DownloadPartStage.Muxing);
        Assert.Equal(1000, muxing.DownloadedBytes);
        Assert.Equal(1000, muxing.TotalBytes);
        Assert.Equal(1, muxing.Progress);

        // A pause reported right after keeps every byte visible and the
        // full progress frozen on the paused row.
        task.ReportStoppedPart(1, "p1", DownloadPartStage.Paused);
        var paused = reports.Last(r => r.Stage == DownloadPartStage.Paused);
        Assert.Equal(1000, paused.DownloadedBytes);
        Assert.Equal(1000, paused.TotalBytes);
        Assert.Equal(1, paused.Progress);
    }

    [Fact]
    public void WithoutComposition_LegacyPerTrackBehaviorIsKept()
    {
        var task = new DownloadTask("1", "url", 0);
        var reports = Track(task);
        task.ReportPart(new(1, "p1", DownloadPartStage.Waiting));

        task.ReportStage(DownloadPartStage.Video);
        task.ReportFileBytes(500, 1000);

        var report = reports.Last();
        Assert.Equal(500, report.DownloadedBytes);
        Assert.Equal(1000, report.TotalBytes);
    }

    [Fact]
    public void ProbedTotals_RefineTheCompositionEstimate()
    {
        var task = new DownloadTask("1", "url", 0);
        var reports = Track(task);
        task.ReportPart(new(1, "p1", DownloadPartStage.Waiting));
        task.ReportTrackComposition(videoBytes: 800, audioBytes: 200);

        task.ReportStage(DownloadPartStage.Video);
        // The server reports a larger video than the bitrate estimate.
        task.ReportFileBytes(400, 1600);

        var report = reports.Last();
        Assert.Equal(1800, report.TotalBytes);
    }

    [Fact]
    public void StartPage_ResetsTheComposition()
    {
        var task = new DownloadTask("1", "url", 0);
        var reports = Track(task);
        task.ReportPart(new(1, "p1", DownloadPartStage.Waiting));
        task.ReportTrackComposition(800, 200);
        task.StartPage(1, 2);
        task.ReportPart(new(2, "p2", DownloadPartStage.Waiting));
        task.ReportStage(DownloadPartStage.Video);

        var report = reports.Last(r => r.Stage == DownloadPartStage.Video);
        Assert.Null(report.TotalBytes);
    }
}
