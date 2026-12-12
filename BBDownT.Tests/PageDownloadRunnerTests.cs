using static BBDownT.Core.Entity.Entity;
using BBDownT.Core.Util;

namespace BBDownT.Tests;

public class PageDownloadRunnerTests
{
    [Fact]
    public async Task CompletedVideoUsesTheExactIndexEvenWhileAnotherPageRuns()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var control = new DownloadPartControl(Path.Combine(directory.FullName, "scratch"));
            var task = new DownloadTask("10", "", 0);
            var video = Path.Combine(directory.FullName, "unrelated.MP4");
            await File.WriteAllTextAsync(video, "video");
            await control.RunAsync(Pages(4)[3], new MyOption(), task, _ =>
            {
                task.AddSavePath(Path.ChangeExtension(video, "srt"));
                task.AddSavePath(video);
                return Task.FromResult(DownloadPageOutcome.AlreadyExists);
            });

            await control.RunAsync(Pages(1)[0], new MyOption(), task, _ =>
            {
                Assert.Null(control.GetCompletedVideo(1));
                Assert.Equal(("4", video), control.GetCompletedVideo(4));
                task.AddSavePath(Path.ChangeExtension(video, "m4a"));
                return Task.FromResult(DownloadPageOutcome.Completed);
            });
            Assert.Null(control.GetCompletedVideo(1));
            File.Delete(video);
            Assert.Null(control.GetCompletedVideo(4));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CompletedVideoRejectsWorkspaceAndChangedPlaylist()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var scratch = directory.CreateSubdirectory("scratch");
            var control = new DownloadPartControl(scratch.FullName);
            var task = new DownloadTask("10", "", 0);
            foreach (var (cid, folder) in new[] { ("1", scratch), ("2", directory), ("3", directory) })
            {
                var path = Path.Combine(folder.FullName, cid + ".mp4");
                await File.WriteAllTextAsync(path, "video");
                await control.RunAsync(new Page(1, "10", cid, "", "Page", 1, 0), new MyOption(), task, _ =>
                {
                    task.AddSavePath(path);
                    return Task.FromResult(DownloadPageOutcome.Completed);
                });
                Assert.Null(control.GetCompletedVideo(1));
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StoppedBatchKeepsOnlyRemainingOutputsAndRequiresFilesOnDisk()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var control = new DownloadPartControl(directory.FullName);
            var task = new DownloadTask("10", "", 0);
            var video = Path.Combine(directory.FullName, "P1.mp4");
            var subtitle = Path.Combine(directory.FullName, "P1.srt");
            await File.WriteAllTextAsync(video, "video");
            await File.WriteAllTextAsync(subtitle, "subtitle");
            await control.RunAsync(Pages(4)[0], new MyOption(), task, _ =>
            {
                task.AddSavePath(video);
                task.AddSavePath(subtitle);
                return Task.FromResult(DownloadPageOutcome.Completed);
            });

            foreach (var index in new[] { 2, 3, 4 })
                control.SetState(index, DownloadPartStage.Paused);
            foreach (var index in new[] { 2, 3, 4 })
                control.SetState(index, DownloadPartStage.Canceled);
            foreach (var index in new[] { 2, 3, 4 })
            {
                Assert.Empty(control.GetStoppedOutputs([1, index]));
                control.SetState(index, DownloadPartStage.Removed);
            }

            Assert.Equal(new[] { video, subtitle }, control.GetStoppedOutputs([1]));
            File.Delete(video);
            Assert.Empty(control.GetStoppedOutputs([1]));
            Assert.Empty(control.GetStoppedOutputs([]));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ResumeRunsOnlyPausedPartAndKeepsCompletedOutputAndCanceledState()
    {
        var workspace = Directory.CreateTempSubdirectory();
        try
        {
            var output = Path.Combine(workspace.FullName, "completed.mp4");
            await File.WriteAllTextAsync(output, "done");
            var control = new DownloadPartControl(workspace.FullName);
            var pages = Pages(3);
            var first = new DownloadTask("10", "", 0);
            await control.RunAsync(pages[0], new MyOption(), first, _ =>
            {
                first.AddSavePath(output);
                return Task.FromResult(DownloadPageOutcome.Completed);
            });
            control.SetState(2, DownloadPartStage.Canceled);
            control.SetState(3, DownloadPartStage.Paused);
            control.Reset(resumeOnly: true);

            var stages = new Dictionary<int, DownloadPartStage>();
            var resumed = new DownloadTask("10", "", 0) { PartReporter = p => stages[p.Index] = p.Stage };
            var runner = new PageDownloadRunner(_ => false, _ => { }, (_, _) => Task.CompletedTask, _ => { });
            var started = new List<int>();
            await runner.RunAsync(pages, false, 0, page => control.RunAsync(page, new MyOption(), resumed, _ =>
            {
                started.Add(page.index);
                return Task.FromResult(DownloadPageOutcome.Completed);
            }), reportPart: resumed.ReportPart);

            Assert.Equal(3, Assert.Single(started));
            Assert.Equal(output, Assert.Single(resumed.SavePaths));
            Assert.Equal(DownloadPartStage.Existing, stages[1]);
            Assert.Equal(DownloadPartStage.Canceled, stages[2]);
            Assert.Equal(DownloadPartStage.Completed, stages[3]);
            Assert.Equal(DownloadPartStage.Canceled, control.GetState(2));
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ResumingRetainsCompletedOutputsWithoutRunningTheirDownloadAgain()
    {
        var path = Path.GetTempFileName();
        try
        {
            var control = new DownloadPartControl(Path.GetTempPath());
            var option = new MyOption();
            var page = Pages(1)[0];
            var first = new DownloadTask("10", "", 0);
            await control.RunAsync(page, option, first, _ =>
            {
                first.AddSavePath(path);
                return Task.FromResult(DownloadPageOutcome.Completed);
            });

            control.Reset();
            var resumed = new DownloadTask("10", "", 0);
            var outcome = await control.RunAsync(page, option, resumed, _ => throw new InvalidOperationException("Completed part ran again"));
            Assert.Equal(DownloadPageOutcome.AlreadyExists, outcome);
            Assert.Equal(path, Assert.Single(resumed.SavePaths));

            File.Delete(path);
            var restored = await control.RunAsync(page, option, new DownloadTask("10", "", 0), _ =>
                Task.FromResult(DownloadPageOutcome.Completed));
            Assert.Equal(DownloadPageOutcome.Completed, restored);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task PausingAnActivePartRetainsItsDataAndLetsTheNextPartFinish()
    {
        var workspace = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var control = new DownloadPartControl(workspace);
        var parts = new Dictionary<int, DownloadPartStage>();
        var task = new DownloadTask("10", "", 0) { PartReporter = part => parts[part.Index] = part.Stage };
        var runner = new PageDownloadRunner(_ => false, _ => { }, (_, _) => Task.CompletedTask, _ => { });
        var pages = Pages(2);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var partial = Path.Combine(workspace, "1", "partial");
        try
        {
            var running = runner.RunAsync(pages, false, 0, page => control.RunAsync(page, new MyOption(), task, async option =>
            {
                if (page.index == 1)
                {
                    Directory.CreateDirectory(option.TemporaryWorkDir!);
                    await File.WriteAllTextAsync(partial, "retained");
                    started.SetResult();
                    await Task.Delay(Timeout.Infinite, option.CancellationToken);
                }

                return DownloadPageOutcome.Completed;
            }), reportPart: task.ReportPart);

            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            control.SetState(1, DownloadPartStage.Paused);
            await running.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(DownloadPartStage.Paused, parts[1]);
            Assert.Equal(DownloadPartStage.Completed, parts[2]);
            Assert.Equal("retained", await File.ReadAllTextAsync(partial));

            control.SetState(1, DownloadPartStage.Canceled);
            await runner.RunAsync(pages, false, 0, page => control.RunAsync(page, new MyOption(), task, _ =>
            {
                Assert.Equal(2, page.index);
                return Task.FromResult(DownloadPageOutcome.Completed);
            }), reportPart: task.ReportPart);
            Assert.Equal(DownloadPartStage.Canceled, parts[1]);
            Assert.False(File.Exists(partial));

            control.SetState(1, DownloadPartStage.Removed);
            control.Reset();
            await runner.RunAsync(pages, false, 0, page => control.RunAsync(page, new MyOption(), task, _ =>
            {
                Assert.Equal(2, page.index);
                return Task.FromResult(DownloadPageOutcome.Completed);
            }), reportPart: task.ReportPart);
            Assert.Equal(DownloadPartStage.Removed, parts[1]);
        }
        finally
        {
            if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public async Task SameAidDifferentCidsAreDownloadedAndArchivedIndividually()
    {
        var pages = Pages(3);
        var archive = new HashSet<string>();
        var downloaded = new List<string>();
        var runner = new PageDownloadRunner(archive.Contains, key => archive.Add(key), (_, _) => Task.CompletedTask, _ => { });

        await runner.RunAsync(pages, true, 0, page =>
        {
            downloaded.Add(page.cid);
            return Task.FromResult(DownloadPageOutcome.Completed);
        }, pages);
        await runner.RunAsync(pages, true, 0, _ => throw new Exception("Every CID should be archived"), pages);

        Assert.Equal(new[] { "1", "2", "3" }, downloaded);
        Assert.Equal(new[] { "10:1", "10:2", "10:3" }, archive.Order());
    }

    [Fact]
    public async Task LegacyAidDoesNotSkipMultiPageVideoEvenWhenOnlyOnePageIsSelected()
    {
        var allPages = Pages(3);
        var archive = new HashSet<string> { "10", "10:1" };
        var downloaded = new List<string>();
        var runner = new PageDownloadRunner(archive.Contains, key => archive.Add(key), (_, _) => Task.CompletedTask, _ => { });

        await runner.RunAsync([allPages[1]], true, 0, page =>
        {
            downloaded.Add(page.cid);
            return Task.FromResult(DownloadPageOutcome.Completed);
        }, allPages);

        Assert.Equal(new[] { "2" }, downloaded);
        Assert.Contains("10:2", archive);
        Assert.DoesNotContain("10:3", archive);
        Assert.Contains("10", archive);
    }

    [Fact]
    public async Task UnknownOriginalPageCountCannotTreatLegacyAidAsComplete()
    {
        var archive = new HashSet<string> { "10" };
        var downloaded = false;
        var runner = new PageDownloadRunner(archive.Contains, key => archive.Add(key), (_, _) => Task.CompletedTask, _ => { });

        await runner.RunAsync(Pages(1), true, 0, _ =>
        {
            downloaded = true;
            return Task.FromResult(DownloadPageOutcome.Completed);
        });

        Assert.True(downloaded);
        Assert.Contains("10:1", archive);
    }

    [Fact]
    public async Task LegacyAidStillSkipsConfirmedSinglePageEntriesInASeason()
    {
        var pages = Pages(2);
        pages[1].aid = "20";
        var archive = new HashSet<string> { "10" };
        var downloaded = new List<string>();
        var runner = new PageDownloadRunner(archive.Contains, key => archive.Add(key), (_, _) => Task.CompletedTask, _ => { });

        await runner.RunAsync(pages, true, 0, page =>
        {
            downloaded.Add(page.aid);
            return Task.FromResult(DownloadPageOutcome.Completed);
        }, pages);

        Assert.Equal(new[] { "20" }, downloaded);
        Assert.Contains("20:2", archive);
    }

    [Fact]
    public async Task WaitsOnlyBetweenPagesThatStartDownloading()
    {
        var events = new List<string>();
        var runner = new PageDownloadRunner(
            key => { events.Add("check:" + key); return key == "10:1"; },
            key => events.Add("archive:" + key),
            (ms, _) => { events.Add("delay:" + ms); return Task.CompletedTask; },
            message => events.Add("log:" + message));

        await runner.RunAsync(Pages(3), true, 2, page =>
        {
            events.Add("download:" + page.cid);
            return Task.FromResult(DownloadPageOutcome.Completed);
        });

        Assert.Equal(new[]
        {
            "check:10:1", "log:开始解析P1: 10... (1 of 3)", "log:P1已下载过, 跳过下载...",
            "check:10:2", "log:开始解析P2: 10... (2 of 3)", "download:2", "archive:10:2",
            "check:10:3", "log:停顿2秒...", "delay:2000", "log:开始解析P3: 10... (3 of 3)",
            "download:3", "archive:10:3", "log:任务完成"
        }, events);
    }

    [Theory]
    [InlineData(nameof(DownloadPageOutcome.Completed), true)]
    [InlineData(nameof(DownloadPageOutcome.InfoOnly), false)]
    public async Task ConnectsMediaOutcomesToArchiveWrites(string outcome, bool shouldArchive)
    {
        var archived = new List<string>();
        var runner = new PageDownloadRunner(_ => false, archived.Add,
            (_, _) => throw new Exception("One selected page must not wait"), _ => { });

        await runner.RunAsync(Pages(1), true, 10, _ => Task.FromResult(Enum.Parse<DownloadPageOutcome>(outcome)));

        Assert.Equal(shouldArchive ? new[] { "10:1" } : [], archived);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task DisabledArchivesAndNonpositiveDelayHaveNoSideEffects(int delay)
    {
        var downloaded = new List<string>();
        var runner = new PageDownloadRunner(
            _ => throw new Exception("Archive read must be disabled"),
            _ => throw new Exception("Archive write must be disabled"),
            (_, _) => throw new Exception("Delay must be disabled"), _ => { });

        await runner.RunAsync(Pages(2), false, delay, page =>
        {
            downloaded.Add(page.cid);
            return Task.FromResult(DownloadPageOutcome.Completed);
        });

        Assert.Equal(new[] { "1", "2" }, downloaded);
    }

    [Fact]
    public async Task FailedOutcomeContinuesLaterPagesAndReportsBatchFailure()
    {
        var events = new List<string>();
        var archived = new List<string>();
        var runner = new PageDownloadRunner(_ => false,
            archived.Add, (_, _) => Task.CompletedTask, events.Add);

        var error = await Assert.ThrowsAsync<PageDownloadBatchException>(() => runner.RunAsync(Pages(2), true, 0, page =>
        {
            events.Add("download:" + page.cid);
            return Task.FromResult(page.index == 1 ? DownloadPageOutcome.Failed : DownloadPageOutcome.Completed);
        }));

        Assert.Equal(new[] { 1 }, error.FailedPages);
        Assert.Equal(new[] { "10:2" }, archived);
        Assert.Contains("download:2", events);
        Assert.Contains(events, message => message.StartsWith("P1 下载失败："));
        Assert.DoesNotContain("任务完成", events);
    }

    [Fact]
    public async Task PropagatesPageExceptionWithoutAddingRetries()
    {
        var failure = new IOException("page failure");
        var secondFailure = new InvalidDataException("bad page");
        var attempted = new List<int>();
        var archived = new List<string>();
        var runner = new PageDownloadRunner(_ => false, archived.Add, (_, _) => Task.CompletedTask, _ => { });

        var actual = await Assert.ThrowsAsync<PageDownloadBatchException>(() => runner.RunAsync(Pages(3), true, 0, page =>
        {
            attempted.Add(page.index);
            return page.index switch
            {
                1 => Task.FromException<DownloadPageOutcome>(failure),
                3 => Task.FromException<DownloadPageOutcome>(secondFailure),
                _ => Task.FromResult(DownloadPageOutcome.Completed)
            };
        }));

        Assert.Equal(new[] { 1, 2, 3 }, attempted);
        Assert.Equal(new[] { 1, 3 }, actual.FailedPages);
        Assert.Same(failure, actual.InnerExceptions[0].InnerException);
        Assert.Same(secondFailure, actual.InnerExceptions[1].InnerException);
        Assert.Equal(new[] { "10:2" }, archived);
        Assert.Contains("P1", actual.Message);
        Assert.Contains("P3", actual.Message);
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("wrapped-cancellation")]
    [InlineData("wrapped-fatal")]
    [InlineData("subtitles")]
    public async Task StoppingFailures_EndTheBatchImmediately(string kind)
    {
        Exception failure = kind switch
        {
            "cancelled" => new OperationCanceledException("user cancelled"),
            "wrapped-cancellation" => new IOException("cancelled download", new OperationCanceledException()),
            "wrapped-fatal" => new IOException("clip failed", new OutOfMemoryException()),
            _ => new SubtitleUnavailableException("获取字幕失败", new IOException("offline"))
        };
        var attempts = 0;
        var archived = new List<string>();
        var runner = new PageDownloadRunner(_ => false, archived.Add, (_, _) => Task.CompletedTask, _ => { });

        var actual = await Assert.ThrowsAnyAsync<Exception>(() => runner.RunAsync(Pages(3), true, 0, _ =>
        {
            attempts++;
            return Task.FromException<DownloadPageOutcome>(failure);
        }));

        Assert.Same(failure, actual);
        Assert.Equal(1, attempts);
        Assert.Empty(archived);
    }

    [Fact]
    public async Task ExhaustedHttpTimeoutDoesNotPreventNextPage()
    {
        var timeout = new TaskCanceledException("HTTP timeout", new TimeoutException());
        var failure = new IOException("clip failed", new DownloadInterruptedException("media request timed out", timeout));
        var attempted = new List<int>();
        var runner = new PageDownloadRunner(_ => false, _ => { }, (_, _) => Task.CompletedTask, _ => { });

        var error = await Assert.ThrowsAsync<PageDownloadBatchException>(() => runner.RunAsync(Pages(2), false, 0, page =>
        {
            attempted.Add(page.index);
            return page.index == 1 ? Task.FromException<DownloadPageOutcome>(failure)
                : Task.FromResult(DownloadPageOutcome.Completed);
        }));

        Assert.Equal(new[] { 1, 2 }, attempted);
        Assert.Same(failure, Assert.Single(error.InnerExceptions).InnerException);
    }

    [Fact]
    public async Task CancellationTokenStopsBeforeStartingAnotherPage()
    {
        using var source = new CancellationTokenSource();
        var attempted = new List<int>();
        var archived = new List<string>();
        var runner = new PageDownloadRunner(_ => false, archived.Add, (_, _) => Task.CompletedTask, _ => { });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(Pages(2), true, 0, page =>
        {
            attempted.Add(page.index);
            source.Cancel();
            return Task.FromResult(DownloadPageOutcome.Completed);
        }, cancellationToken: source.Token));

        Assert.Equal(new[] { 1 }, attempted);
        Assert.Equal(new[] { "10:1" }, archived);
    }

    [Fact]
    public async Task CancellationInterruptsTheWaitBetweenPages()
    {
        using var source = new CancellationTokenSource();
        var attempts = 0;
        var delays = 0;
        var runner = new PageDownloadRunner(_ => false, _ => { }, (milliseconds, token) =>
        {
            Assert.Equal(source.Token, token);
            Assert.Equal(60_000, milliseconds);
            delays++;
            source.Cancel();
            return Task.Delay(milliseconds, token);
        }, _ => { });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(Pages(2), false, 60, _ =>
        {
            attempts++;
            return Task.FromResult(DownloadPageOutcome.Completed);
        }, cancellationToken: source.Token));

        Assert.Equal(1, delays);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task ArchivePersistenceFailureIsNotHiddenAsMediaFailure()
    {
        var failure = new IOException("archive is not writable");
        var attempts = 0;
        var runner = new PageDownloadRunner(_ => false, _ => throw failure, (_, _) => Task.CompletedTask, _ => { });

        var actual = await Assert.ThrowsAsync<IOException>(() => runner.RunAsync(Pages(2), true, 0, _ =>
        {
            attempts++;
            return Task.FromResult(DownloadPageOutcome.Completed);
        }));

        Assert.Same(failure, actual);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task AwaitsEachPageBeforeStartingTheNext()
    {
        var release = new TaskCompletionSource<DownloadPageOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new List<string>();
        var runner = new PageDownloadRunner(_ => false, _ => { }, (_, _) => Task.CompletedTask, _ => { });
        var running = runner.RunAsync(Pages(2), false, 0, page =>
        {
            started.Add(page.cid);
            return page.index == 1 ? release.Task : Task.FromResult(DownloadPageOutcome.Completed);
        });
        try
        {
            Assert.Equal(new[] { "1" }, started);
            Assert.False(running.IsCompleted);
        }
        finally { release.TrySetResult(DownloadPageOutcome.Completed); await running; }
        Assert.Equal(new[] { "1", "2" }, started);
    }

    [Fact]
    public async Task ConsecutiveNetworkFailuresStopTheRemainingPages()
    {
        var attempted = new List<int>();
        var runner = new PageDownloadRunner(_ => false, _ => { }, (_, _) => Task.CompletedTask, _ => { });

        var error = await Assert.ThrowsAsync<PageDownloadBatchException>(() => runner.RunAsync(Pages(5), false, 0, page =>
        {
            attempted.Add(page.index);
            return Task.FromException<DownloadPageOutcome>(new TaskCanceledException("HTTP timeout", new TimeoutException()));
        }));

        Assert.Equal(new[] { 1, 2, 3 }, attempted);
        Assert.Equal(new[] { 1, 2, 3 }, error.FailedPages);
        Assert.Contains("因连续网络错误，剩余 2 个分P未处理", error.Message);
    }

    [Fact]
    public async Task RateLimitedApiAnswersCountAsNetworkFailures()
    {
        var attempted = new List<int>();
        var runner = new PageDownloadRunner(_ => false, _ => { }, (_, _) => Task.CompletedTask, _ => { });

        var error = await Assert.ThrowsAsync<PageDownloadBatchException>(() => runner.RunAsync(Pages(4), false, 0, page =>
        {
            attempted.Add(page.index);
            return Task.FromException<DownloadPageOutcome>(new BilibiliApiException("获取播放地址失败：请求过于频繁（错误码 -412）", -412));
        }));

        Assert.Equal(new[] { 1, 2, 3 }, attempted);
        Assert.Contains("剩余 1 个分P未处理", error.Message);
    }

    [Fact]
    public async Task OtherFailuresOrASuccessInBetweenDoNotStopTheBatch()
    {
        var attempted = new List<int>();
        var runner = new PageDownloadRunner(_ => false, _ => { }, (_, _) => Task.CompletedTask, _ => { });

        var error = await Assert.ThrowsAsync<PageDownloadBatchException>(() => runner.RunAsync(Pages(7), false, 0, page =>
        {
            attempted.Add(page.index);
            return page.index switch
            {
                3 => Task.FromResult(DownloadPageOutcome.Completed),
                <= 5 => Task.FromException<DownloadPageOutcome>(new TaskCanceledException("HTTP timeout", new TimeoutException())),
                _ => Task.FromException<DownloadPageOutcome>(new BilibiliApiException("获取播放地址失败：啥都木有（错误码 -404）", -404))
            };
        }));

        Assert.Equal(Enumerable.Range(1, 7), attempted);
        Assert.Equal(new[] { 1, 2, 4, 5, 6, 7 }, error.FailedPages);
        Assert.DoesNotContain("未处理", error.Message);
    }

    [Theory]
    [InlineData(4, 2)]
    [InlineData(2, 0)]
    public async Task SubtitleFailureAfterEarlierFailures_ReportsTheWholeBatch(int pageCount, int skipped)
    {
        var earlier = new InvalidDataException("bad page");
        var subtitles = new SubtitleUnavailableException("获取字幕失败", new IOException("offline"));
        var attempted = new List<int>();
        var logs = new List<string>();
        var runner = new PageDownloadRunner(_ => false, _ => { }, (_, _) => Task.CompletedTask, logs.Add);

        var error = await Assert.ThrowsAsync<PageDownloadBatchException>(() => runner.RunAsync(Pages(pageCount), false, 0, page =>
        {
            attempted.Add(page.index);
            return Task.FromException<DownloadPageOutcome>(page.index == 1 ? earlier : subtitles);
        }));

        Assert.Equal(new[] { 1, 2 }, attempted);
        Assert.Equal(new[] { 1, 2 }, error.FailedPages);
        Assert.Same(subtitles, error.InnerExceptions[1].InnerException);
        if (skipped > 0) Assert.Contains($"因字幕获取失败，剩余 {skipped} 个分P未处理", error.Message);
        else Assert.DoesNotContain("未处理", error.Message);
        Assert.DoesNotContain("任务完成", logs);
    }

    [Theory]
    [InlineData(false, false, false, "")]
    [InlineData(true, false, false, ":audio")]
    [InlineData(false, true, false, ":video")]
    [InlineData(false, false, true, ":streams")]
    [InlineData(true, false, true, ":streams:audio")]
    [InlineData(false, true, true, ":streams:video")]
    [InlineData(true, true, false, ":streams")]
    public void EachStreamSelectionHasItsOwnArchiveKey(bool audioOnly, bool videoOnly, bool skipMux, string expected)
    {
        var option = new MyOption { AudioOnly = audioOnly, VideoOnly = videoOnly, SkipMux = skipMux };
        Program.HandleConflictingOptions(option);

        Assert.Equal(expected, Program.GetArchiveVariant(option));
    }

    [Theory]
    [InlineData(false, false, false, false, true)]
    [InlineData(true, false, false, false, false)]
    [InlineData(false, true, false, false, false)]
    [InlineData(false, false, true, false, false)]
    [InlineData(false, false, false, true, false)]
    public void InfoAndArtifactOnlyRunsDoNotReadTheMediaArchive(bool info, bool subOnly, bool coverOnly, bool danmakuOnly, bool expected)
    {
        var option = new MyOption { OnlyShowInfo = info, SubOnly = subOnly, CoverOnly = coverOnly, DanmakuOnly = danmakuOnly };

        Assert.Equal(expected, Program.ReadsMediaArchive(option));
    }

    [Fact]
    public async Task PartialVariantsAreArchivedSeparatelyFromTheFullVideo()
    {
        var pages = Pages(1);
        var archive = new HashSet<string> { "10", "10:1" };
        var downloads = 0;
        var runner = new PageDownloadRunner(archive.Contains, key => archive.Add(key), (_, _) => Task.CompletedTask, _ => { });

        await runner.RunAsync(pages, true, 0, _ =>
        {
            downloads++;
            return Task.FromResult(DownloadPageOutcome.Completed);
        }, pages, archiveVariant: ":audio");
        await runner.RunAsync(pages, true, 0, _ => throw new Exception("The audio variant is archived"), pages, archiveVariant: ":audio");

        Assert.Equal(1, downloads);
        Assert.Contains("10:1:audio", archive);
    }

    [Fact]
    public async Task EmptySelectionOnlyLogsCompletion()
    {
        var logs = new List<string>();
        var runner = new PageDownloadRunner(_ => throw new Exception("No archive reads"),
            _ => throw new Exception("No archive writes"), (_, _) => throw new Exception("No delay"), logs.Add);

        await runner.RunAsync([], true, 10, _ => throw new Exception("No page downloads"));

        Assert.Equal(new[] { "任务完成" }, logs);
    }

    private static List<Page> Pages(int count) => Enumerable.Range(1, count)
        .Select(index => new Page(index, "10", index.ToString(), "", "Page", 1, 0)).ToList();
}
