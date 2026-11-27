using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace BBDownT;

internal static partial class BBDownTLoginUtil
{
    internal static async Task SaveLoginDataAsync(string path, string content,
        Func<string, string, Task>? write = null)
    {
        if (write is not null) { await write(path, content); return; }
        WritePrivateFile(path, Encoding.UTF8.GetBytes(content));
    }

    internal static void WritePrivateFile(string path, ReadOnlySpan<byte> content)
    {
        var temporary = path + $".writing-{Guid.NewGuid():N}";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var created = false;
        try
        {
            using (var stream = new FileStream(temporary, options))
            {
                created = true;
                stream.Write(content);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (created && File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
