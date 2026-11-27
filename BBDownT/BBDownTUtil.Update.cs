using System;
using System.Threading.Tasks;
using static BBDownT.Core.Logger;
using static BBDownT.Core.Util.HTTPUtil;

namespace BBDownT;

static partial class BBDownTUtil
{
    public static async Task CheckUpdateAsync()
    {
        try
        {
            var current = BBDownTSelfUpdater.CurrentVersion();
            if (current is null) return;
            string redirectUrl = await GetWebLocationAsync(AppHttpClient,
                "https://github.com/LOVAHE/BBDownT/releases/latest",
                sendCookie: false, log: message => LogDebug("{0}", message));
            string latestVer = redirectUrl.Replace("https://github.com/LOVAHE/BBDownT/releases/tag/", "");
            latestVer = latestVer.TrimStart('v', 'V');
            if (IsNewerVersion(current, latestVer))
            {
                Console.Title = $"发现新版本：{latestVer}";
                LogColor($"发现新版本：{latestVer}");
            }
        }
        catch (Exception)
        {
            ;
        }
    }

    internal static bool IsNewerVersion(BBDownTSelfUpdater.ReleaseVersion current, string candidateVersion)
        => BBDownTSelfUpdater.ReleaseVersion.TryParse(candidateVersion, out var candidate) && candidate > current;
}
