using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace BBDownT.Tests;

public class MultiThreadDownloadTests
{
    [Fact]
    public async Task SameLengthOldTrackCannotReplaceTheNewResource()
    {
        using var files = new MediaTestDirectory();
        var destination = files.Write("track.mp4", "OLD!");
        var expectedClip = files.FilePath("00000_track.vclip");
        files.FilePath("00000_track.vclip.resume");
        files.FilePath("track.mp4.resume");
        var requests = new List<string>();
        using var client = new HttpClient(new DelegateHandler(request =>
        {
            requests.Add(request.Headers.Range?.ToString() ?? "size probe");
            var response = new HttpResponseMessage(request.Headers.Range is null
                ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent("NEW!"u8.ToArray())
            };
            if (request.Headers.Range is not null)
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 3, 4);
            return response;
        }));

        var config = new BBDownTDownloadUtil.DownloadConfig { ResourceIdentity = "track" };
        var manifest = await BBDownTDownloadUtil.MultiThreadDownloadFileAsync(
            "https://cdn.test/new-quality.mp4", destination, config, client);

        Assert.Equal(new[] { "size probe", "bytes=0-3" }, requests);
        Assert.Equal(new[] { expectedClip }, manifest);
        Assert.Equal("OLD!", File.ReadAllText(destination));
        await BBDownTDownloadUtil.MergeTrackClipsAsync(manifest, destination, config);
        Assert.Equal("NEW!", File.ReadAllText(destination));
        Assert.False(File.Exists(expectedClip));
    }

    [Fact]
    public async Task FailedReplacementPreservesThePreviouslyCompletedTrack()
    {
        using var files = new MediaTestDirectory();
        var destination = files.Write("track.mp4", "OLD!");
        files.FilePath("00000_track.vclip");
        using var client = new HttpClient(new DelegateHandler(request => request.Headers.Range is null
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("NEW!"u8.ToArray()) }
            : throw new HttpRequestException("new resource unavailable")));

        await Assert.ThrowsAnyAsync<Exception>(() => BBDownTDownloadUtil.MultiThreadDownloadFileAsync(
            "https://cdn.test/new-quality.mp4", destination,
            new() { RetryDelay = (_, _) => Task.CompletedTask }, client));

        Assert.Equal("OLD!", File.ReadAllText(destination));
    }

    [Fact]
    public async Task ResignedMirrorUrlKeepsACompletedStronglyValidatedTrack()
    {
        // The original download signed off on a different CDN mirror. Re-parsing
        // hands out another host with fresh signing parameters, so neither the URL
        // hash nor the object hash can match. The unchanged strong validator plus
        // the verified local bytes must still short-circuit the download.
        const string oldUrl = "https://mirror-a.test/upgcxcode/aa/bb/track.m4s?uparams=qn&upsig=oldsig&deadline=1&trid=1&qn=64";
        const string newUrl = "https://mirror-b.test/upgcxcode/aa/bb/track.m4s?uparams=qn&upsig=newsig&deadline=2&trid=2&qn=64";
        var bytes = new byte[] { 7, 1, 2, 3, 4, 5, 6 };
        using var files = new MediaTestDirectory();
        var destination = files.FilePath("track.mp4");
        files.FilePath("track.mp4.resume");
        await File.WriteAllBytesAsync(destination, bytes);
        var validator = new DownloadResumeValidator("\"version\"", null);
        await new DownloadResumeState("track", DownloadResumeState.SourceHash(oldUrl), 0, null,
            bytes.Length, true, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), validator)
        { SourceObjectHash = DownloadMediaSource.CreateObjectHash(oldUrl) }
            .SaveAsync(destination + ".resume");
        var rangeRequests = 0;
        using var client = new HttpClient(new DelegateHandler(request =>
        {
            if (request.Headers.Range is not null)
            {
                rangeRequests++;
                throw new HttpRequestException("the completed track must not be re-downloaded");
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
            response.Content.Headers.ContentLength = bytes.Length;
            response.Headers.ETag = new EntityTagHeaderValue("\"version\"");
            return response;
        }));

        var clips = await BBDownTDownloadUtil.MultiThreadDownloadFileAsync(newUrl, destination,
            new() { ResourceIdentity = "track" }, client);

        Assert.Empty(clips);
        Assert.Equal(0, rangeRequests);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(destination));
    }

    [Fact]
    public async Task ResignedMirrorUrlReplacesATrackWhoseValidatorChanged()
    {
        // Same mirror drift, but the validator moved: the bytes are a different
        // representation and the completed track must be replaced.
        const string oldUrl = "https://mirror-a.test/upgcxcode/aa/bb/track.m4s?uparams=qn&upsig=oldsig&deadline=1&trid=1&qn=64";
        const string newUrl = "https://mirror-b.test/upgcxcode/aa/bb/track.m4s?uparams=qn&upsig=newsig&deadline=2&trid=2&qn=64";
        var bytes = new byte[] { 7, 1, 2, 3, 4, 5, 6 };
        using var files = new MediaTestDirectory();
        var destination = files.FilePath("track.mp4");
        files.FilePath("track.mp4.resume");
        files.FilePath("00000_track.vclip");
        files.FilePath("00000_track.vclip.resume");
        await File.WriteAllBytesAsync(destination, bytes);
        var validator = new DownloadResumeValidator("\"version\"", null);
        await new DownloadResumeState("track", DownloadResumeState.SourceHash(oldUrl), 0, null,
            bytes.Length, true, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), validator)
            .SaveAsync(destination + ".resume");
        using var client = new HttpClient(new DelegateHandler(request =>
        {
            if (request.Headers.Range is null)
            {
                var probe = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                probe.Content.Headers.ContentLength = bytes.Length;
                probe.Headers.ETag = new EntityTagHeaderValue("\"reencoded\"");
                return probe;
            }

            var range = request.Headers.Range.Ranges.Single();
            var stream = new MemoryStream(bytes);
            stream.Position = range.From ?? 0;
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(stream) };
            response.Content.Headers.ContentLength = (range.To ?? bytes.Length - 1) - (range.From ?? 0) + 1;
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(range.From ?? 0, range.To ?? bytes.Length - 1, bytes.Length);
            response.Headers.ETag = new EntityTagHeaderValue("\"reencoded\"");
            return response;
        }));

        var clips = await BBDownTDownloadUtil.MultiThreadDownloadFileAsync(newUrl, destination,
            new() { ResourceIdentity = "track" }, client);

        Assert.NotEmpty(clips);
    }
}
