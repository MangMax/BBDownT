using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BBDownT;

internal static class DownloadCoverCache
{
    private static readonly SemaphoreSlim Gate = new(1);

    internal static string GetPath(string directory, string videoId, string partId)
        => Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{videoId}:{partId}"))) + ".jpg");

    internal static async Task SaveAsync(string path, string url, CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(path))
                await Program.DownloadCoverForMuxAsync(new MyOption { CancellationToken = cancellationToken }, url, path);
        }
        finally
        {
            Gate.Release();
        }
    }
}
