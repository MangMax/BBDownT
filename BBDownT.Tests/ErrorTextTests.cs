using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using BBDownT.Core.Util;

namespace BBDownT.Tests;

public class ErrorTextTests
{
    private const string PrivateMessage = "https://name:password@example.test/path?access_token=secret#cookie SESSDATA=secret";

    [Theory]
    [InlineData(-101, ErrorText.FailureKind.NeedLogin)]
    [InlineData(-352, ErrorText.FailureKind.RateLimited)]
    [InlineData(-412, ErrorText.FailureKind.RateLimited)]
    [InlineData(-404, ErrorText.FailureKind.NotFound)]
    [InlineData(0, ErrorText.FailureKind.None)]
    public void Classify_ApiErrors_MapToActionableKinds(int code, ErrorText.FailureKind expected)
        => Assert.Equal(expected, ErrorText.Classify(new BilibiliApiException("操作失败", code)));

    [Theory]
    [InlineData("该视频仅限大会员观看", ErrorText.FailureKind.NeedVip)]
    [InlineData("抱歉，根据版权方要求，您所在的地区无法观看本片", ErrorText.FailureKind.RegionLocked)]
    [InlineData("视频不存在或已被删除", ErrorText.FailureKind.NotFound)]
    [InlineData("请先登录", ErrorText.FailureKind.NeedLogin)]
    public void Classify_ApiMessages_MapToActionableKinds(string message, ErrorText.FailureKind expected)
        => Assert.Equal(expected, ErrorText.Classify(new BilibiliApiException(message, -999)));

    [Fact]
    public void Classify_TransportAndDiskFailures()
    {
        Assert.Equal(ErrorText.FailureKind.Network,
            ErrorText.Classify(new HttpRequestException(HttpRequestError.ConnectionError, "connection failed")));
        Assert.Equal(ErrorText.FailureKind.Network, ErrorText.Classify(new SocketException((int)SocketError.ConnectionReset)));
        Assert.Equal(ErrorText.FailureKind.Disk, ErrorText.Classify(new IOException("disk full")));
        Assert.Equal(ErrorText.FailureKind.Disk, ErrorText.Classify(new UnauthorizedAccessException("access denied")));
        Assert.Equal(ErrorText.FailureKind.NotFound,
            ErrorText.Classify(new HttpRequestException("missing", null, HttpStatusCode.NotFound)));
        Assert.Equal(ErrorText.FailureKind.RateLimited,
            ErrorText.Classify(new HttpRequestException("slow down", null, (HttpStatusCode)412)));
        Assert.Equal(ErrorText.FailureKind.None,
            ErrorText.Classify(new HttpRequestException("server error", null, HttpStatusCode.InternalServerError)));
    }

    [Fact]
    public void Classify_StaleResource_InterruptedTransfersAreNotDiskFailures()
    {
        Assert.Equal(ErrorText.FailureKind.StaleResource,
            ErrorText.Classify(new InvalidDataException("远端资源版本已变化，请重新解析后重试")));
        // 续传被打断时链上常伴生读写 IOException，主因仍是资源版本变化，不能误报磁盘故障.
        Assert.Equal(ErrorText.FailureKind.StaleResource,
            ErrorText.Classify(new InvalidDataException("远端资源版本已变化，请重新解析后重试",
                new IOException("无法读取数据"))));
        Assert.Equal(ErrorText.FailureKind.Disk, ErrorText.Classify(new IOException("disk full")));
    }

    [Fact]
    public void ArgumentErrors_DoNotShowTheParameterName()
    {
        Assert.Equal("分P参数无效: 9。", ErrorText.Describe(new ArgumentException("分P参数无效: 9。", "selection")));
        Assert.Equal("分P参数无效: 9。", ErrorText.Describe(new ResourceKeyArgumentException("分P参数无效: 9。", "selection")));
    }

    private sealed class ResourceKeyArgumentException(string message, string paramName) : ArgumentException(message, paramName)
    {
        public override string Message => $"分P参数无效: 9。 Arg_ParamName_Name, {ParamName}";
    }

    [Fact]
    public void TransportFailures_AreSummarizedWithoutTheirMessages()
    {
        Assert.Equal("域名解析失败", ErrorText.Describe(new HttpRequestException(HttpRequestError.NameResolutionError,
            PrivateMessage, new SocketException((int)SocketError.HostNotFound))));
        Assert.Equal("服务器返回 HTTP 403", ErrorText.Describe(new HttpRequestException(PrivateMessage, null, HttpStatusCode.Forbidden)));
        Assert.Equal("请求超时", ErrorText.Describe(new TaskCanceledException(PrivateMessage, new TimeoutException(PrivateMessage))));
        Assert.Equal("TLS 安全连接失败", ErrorText.Describe(new HttpRequestException(PrivateMessage, new AuthenticationException(PrivateMessage))));
        Assert.Equal("网络连接失败（ConnectionReset）", ErrorText.Describe(new IOException("net_io_readfailure, Connection reset by peer",
            new SocketException((int)SocketError.ConnectionReset))));
    }

    [Fact]
    public void OwnMessages_AreShownWithoutCredentialsOrQueryStrings()
    {
        var description = ErrorText.Describe(new IOException(PrivateMessage));

        Assert.Contains("https://example.test/path", description);
        Assert.DoesNotContain("password", description);
        Assert.DoesNotContain("access_token", description);
        Assert.DoesNotContain("SESSDATA=secret", description);
    }

    [Fact]
    public void Context_IsCombinedWithTheRootCause()
    {
        Assert.Equal("分片 3 下载失败（服务器返回 HTTP 502）", ErrorText.Describe(
            new IOException("分片 3 下载失败", new HttpRequestException("bad gateway", null, HttpStatusCode.BadGateway))));
        Assert.Equal("任务失败：磁盘已满", ErrorText.Describe(new InvalidOperationException("任务失败", new IOException("磁盘已满"))));
    }

    [Fact]
    public void ApiRefusals_KeepTheirReason()
    {
        var refusal = new BilibiliApiException("获取视频信息失败：啥都木有（错误码 -404）", -404);

        Assert.Equal(refusal.Message, ErrorText.Describe(new IOException("wrapped", refusal)));
        Assert.False(ErrorText.SuggestsUpdate(refusal));
    }

    [Fact]
    public void PageBatch_KeepsItsSummaryWhenTheFirstFailureIsAnApiRefusal()
    {
        var batch = new PageDownloadBatchException(
        [
            (1, new BilibiliApiException("获取播放地址失败：啥都木有（错误码 -404）", -404)),
            (3, new HttpRequestException(PrivateMessage, null, HttpStatusCode.BadGateway))
        ], 2);

        var description = ErrorText.Describe(batch);

        Assert.Contains("本批次有 2 个分P下载失败：P1、P3", description);
        Assert.Contains("剩余 2 个分P未处理", description);
        Assert.Contains("P1：获取播放地址失败：啥都木有（错误码 -404）", description);
        Assert.Contains("P3：服务器返回 HTTP 502", description);
        Assert.DoesNotContain("password", description);
    }

    [Fact]
    public void ResourceKeys_BecomeReadableDescriptions()
    {
        Assert.Equal("接口返回的数据格式与预期不同", ErrorText.Describe(new KeyNotFoundException("Arg_KeyNotFound")));
        Assert.Equal("没有权限读写文件或目录：/data/out.mp4",
            ErrorText.Describe(new UnauthorizedAccessException("UnauthorizedAccess_IODenied_Path, /data/out.mp4")));
    }

    [Fact]
    public void ProtobufFailuresAndCancellation_HaveReadableDescriptions()
    {
        var protobuf = Assert.ThrowsAny<Google.Protobuf.InvalidProtocolBufferException>(
            () => BBDownT.Core.Protobuf.PlayViewReply.Parser.ParseFrom(new byte[] { 0 }));

        Assert.Equal("接口返回的数据格式与预期不同", ErrorText.Describe(protobuf));
        Assert.True(ErrorText.SuggestsUpdate(protobuf));
        Assert.Equal("操作已取消", ErrorText.Describe(new OperationCanceledException()));
        Assert.False(ErrorText.SuggestsUpdate(new OperationCanceledException()));
    }

    [Fact]
    public void OnlyUnexpectedResponseShapes_SuggestUpdating()
    {
        Assert.True(ErrorText.SuggestsUpdate(new KeyNotFoundException("Arg_KeyNotFound")));
        Assert.True(ErrorText.SuggestsUpdate(new InvalidOperationException("wrapped", new JsonException())));
        Assert.False(ErrorText.SuggestsUpdate(new HttpRequestException("unavailable", null, HttpStatusCode.ServiceUnavailable)));
        Assert.False(ErrorText.SuggestsUpdate(new IOException("磁盘已满")));
    }
}
