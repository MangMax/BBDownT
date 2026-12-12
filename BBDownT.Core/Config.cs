namespace BBDownT.Core;

public static class Config
{
    private sealed class Credentials
    {
        public string Cookie = "";
        public string Token = "";
        public bool International;
    }

    private static readonly Credentials DefaultCredentials = new();
    private static readonly AsyncLocal<Credentials?> DownloadCredentials = new();
    private static Credentials Current => DownloadCredentials.Value ?? DefaultCredentials;

    // 宿主并行下载时每个任务独立持有凭据，命令行仍使用原来的进程级配置。
    internal static void IsolateDownloadCredentials() => DownloadCredentials.Value = new();

    public static string COOKIE { get => Current.Cookie; set => Current.Cookie = value; }
    internal static bool COOKIE_IS_INTL { get => Current.International; set => Current.International = value; }
    public static string TOKEN { get => Current.Token; set => Current.Token = value; }

    //日志级别
    public static bool DEBUG_LOG { get; set; } = false;
    //BiliPlus Host
    public static string HOST { get; set; } = "api.bilibili.com";
    //BiliPlus EP Host
    public static string EPHOST { get; set; } = "api.bilibili.com";
    //Bili Tv Api Host
    public static string TVHOST { get; set; } = "api.snm0516.aisee.tv";
    //BiliPlus Area
    public static string AREA { get; set; } = "";

    public static string WBI { get; set; } = "";

    public static bool ALLOW_INSECURE_TLS { get; set; } = false;

    public static int MAX_GRPC_MESSAGE_BYTES { get; set; } = 64 * 1024 * 1024;

    public static string[] COOKIE_ALLOWED_DOMAINS { get; set; } =
    [
        "bilibili.com",
        "bilibili.tv",
        "biliintl.com",
        "biliapi.net",
        "api.snm0516.aisee.tv"
    ];

    public static readonly Dictionary<string, string> qualitys = new() {
        {"129","HDR Vivid" },
        {"127","8K 超高清" }, {"126","杜比视界" }, {"125","HDR 真彩" }, {"120","4K 超清" }, {"116","1080P 高帧率" },
        {"112","1080P 高码率" }, {"100","智能修复" }, {"80","1080P 高清" }, {"74","720P 高帧率" },
        {"64","720P 高清" }, {"48","720P 高清" }, {"32","480P 清晰" }, {"16","360P 流畅" },
        {"5","144P 流畅" }, {"6","240P 流畅" }
    };
}
