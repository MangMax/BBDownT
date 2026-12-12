using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static BBDownT.Core.Entity.Entity;
using static BBDownT.Core.Logger;

namespace BBDownT;

internal sealed class OutputOwnership(string indexPath)
{
    internal const string FileName = "BBDownT.outputs";

    internal static OutputOwnership Default { get; } = new(Path.Combine(Program.APP_DIR, FileName));

    // Engines can share an index. Only index reads and appends take this lock.
    private static readonly object gate = new();
    private static readonly Dictionary<string, Reservation> active = new(OutputPathPolicy.PathComparer);
    private Func<string, bool>? artifactExistsOverride;
    private Func<string, string?>? ownerLookupOverride;
    private Dictionary<string, string>? owners;
    private long loadedLength = -1;

    internal OutputOwnership(string indexPath, Func<string, bool> artifactExists,
        Func<string, string?> ownerLookup) : this(indexPath)
    {
        artifactExistsOverride = artifactExists;
        ownerLookupOverride = ownerLookup;
    }

    internal sealed class Reservation(OutputOwnership ownership, string path, string key, Page page) : IDisposable
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private FileStream? handle;
        private int disposed;
        internal string SavePath => path;
        internal string Owner { get; } = Identity(page);
        internal Task Released => released.Task;

        internal void LockStem(string? restrictedRoot) => handle = MediaOutput.LockStem(key, restrictedRoot);

        internal bool WriteMedia(Func<string, int> write)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            if (!MediaOutput.Write(path, write, overwrite: false)) return false;
            ownership.Record(path, page);
            return true;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try { handle?.Dispose(); }
            finally
            {
                lock (active) active.Remove(key);
                released.SetResult();
            }
        }
    }

    // MP4, M4A and sidecars share a stem. Wait for the same page to populate
    // its cache, but let other pages proceed immediately with a different name.
    internal Task<Reservation> ReserveAsync(string savePath, Page page, bool multiPage,
        CancellationToken cancellationToken = default, string? restrictedRoot = null, params string[] sidecars)
        => ReserveAsync(savePath, page, multiPage, cancellationToken, restrictedRoot, sidecars, requireOwner: false);

    internal async Task<Reservation> ReserveAsync(string savePath, Page page, bool multiPage,
        CancellationToken cancellationToken, string? restrictedRoot, string[] sidecars, bool requireOwner)
    {
        foreach (var candidate in Candidates(savePath, page, multiPage))
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var reservation = TryReserve(candidate, page, restrictedRoot, sidecars, out var wait, requireOwner);
                if (reservation is not null) return reservation;
                if (wait is null) break;
                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        throw new InvalidOperationException();
    }

    internal Reservation? TryReserve(string path, Page page, string? restrictedRoot, string[] sidecars, out Task? wait, bool requireOwner = false)
    {
        wait = null;
        path = OutputPathPolicy.ResolveArtifact(path, restrictedRoot);
        var fullPath = Path.GetFullPath(path);
        var key = Path.ChangeExtension(fullPath, null);
        var identity = Identity(page);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        Reservation reservation;
        lock (active)
        {
            if (active.TryGetValue(key, out var other))
            {
                if (other.Owner == identity) wait = other.Released;
                return null;
            }
            reservation = new(this, path, key, page);
            active.Add(key, reservation);
        }

        bool Available(string artifact)
        {
            if (!IsUsableArtifact(artifact)) return true;
            if (!requireOwner) return !IsOwnedByAnother(artifact, page);
            lock (gate) return OwnerOf(artifact) == identity;
        }
        var accepted = false;
        try
        {
            try { reservation.LockStem(restrictedRoot); }
            catch (IOException error) when (MediaOutput.IsLockConflict(error)) { return null; }
            if (!Available(path)) return null;
            if (requireOwner)
            {
                var companion = Path.ChangeExtension(path, Path.GetExtension(path) == ".mp4" ? ".m4a" : ".mp4");
                if (!Available(OutputPathPolicy.ResolveArtifact(companion, restrictedRoot))) return null;
            }
            foreach (var suffix in sidecars)
                if (!Available(OutputPathPolicy.ResolveArtifact(Path.ChangeExtension(path, suffix), restrictedRoot)))
                    return null;
            accepted = true;
            return reservation;
        }
        finally
        {
            if (!accepted) reservation.Dispose();
        }
    }

    private static IEnumerable<string> Candidates(string savePath, Page page, bool multiPage)
    {
        yield return savePath;
        var label = string.IsNullOrEmpty(page.bvid) ? page.DownloadId : page.bvid;
        var suffix = multiPage ? $" [{label} P{page.index}]" : $" [{label}]";
        var fileName = Path.GetFileName(savePath);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var marker = stem.EndsWith(AudioLanguageSelection.VideoOnlyMarker, StringComparison.Ordinal)
            ? AudioLanguageSelection.VideoOnlyMarker : "";
        stem = stem[..^marker.Length];
        var language = Path.GetExtension(stem);
        if (!language.StartsWith(AudioLanguageSelection.LanguageSuffixPrefix, StringComparison.Ordinal)) language = "";
        var titleStem = stem[..^language.Length];
        var extension = Path.GetExtension(fileName);
        var directory = savePath[..^fileName.Length];
        for (var sequence = 1; ; sequence++)
        {
            var disambiguator = sequence == 1 ? suffix : $"{suffix} ({sequence})";
            var ending = disambiguator + language + marker + extension;
            var title = OutputNameLimit.Shorten(titleStem,
                OutputNameLimit.MaxFileNameBytes - Encoding.UTF8.GetByteCount(ending));
            yield return directory + title + ending;
        }
    }

    internal string[] IndexedVideos(Page page, string directory)
    {
        var matches = new List<string>();
        var identity = Identity(page);
        lock (gate)
        {
            var index = Owners();
            if (!ReferenceEquals(index, owners)) return []; // Incomplete read cannot establish uniqueness.
            foreach (var (path, owner) in index)
                if (owner == identity && path.EndsWith(".mp4", OutputPathPolicy.PathComparison)
                    && string.Equals(Path.GetDirectoryName(path), directory, OutputPathPolicy.PathComparison))
                    matches.Add(path);
        }
        return matches.ToArray();
    }

    internal bool IsOwnedByAnother(string path, Page page)
    {
        lock (gate)
        {
            var owner = OwnerOf(path);
            return owner is not null && owner != Identity(page);
        }
    }

    private bool IsUsableArtifact(string path) => artifactExistsOverride?.Invoke(path) ?? Program.IsUsableArtifact(path);

    private string? OwnerOf(string path)
    {
        var fullPath = Path.GetFullPath(path);
        return ownerLookupOverride is not null
            ? ownerLookupOverride(fullPath)
            : Owners().GetValueOrDefault(fullPath);
    }

    internal void Record(string savePath, Page page)
    {
        var path = Path.GetFullPath(savePath);
        if (path.AsSpan().IndexOfAny('\r', '\n') >= 0) return;
        var identity = Identity(page);
        lock (gate)
        {
            var current = Owners();
            if (current.TryGetValue(path, out var owner) && owner == identity) return;
            try
            {
                var line = $"{identity}\t{path}\n";
                var expectedLength = loadedLength + Encoding.UTF8.GetByteCount(line);
                File.AppendAllText(indexPath, line);
                if (ReferenceEquals(current, owners) && IndexLength() == expectedLength)
                {
                    current[path] = identity;
                    loadedLength = expectedLength;
                }
                else owners = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogDebug("记录输出文件失败: {0}", ex.Message);
            }
        }
    }

    private Dictionary<string, string> Owners()
    {
        var length = IndexLength();
        if (owners is not null && length == loadedLength) return owners;
        var loaded = new Dictionary<string, string>(OutputPathPolicy.PathComparer);
        if (length > 0)
        {
            try
            {
                foreach (var line in File.ReadLines(indexPath))
                {
                    var separator = line.IndexOf('\t');
                    if (separator > 0) loaded[line[(separator + 1)..]] = line[..separator];
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogDebug("读取{0}失败: {1}", FileName, ex.Message);
                return loaded;
            }
        }
        owners = loaded;
        loadedLength = length;
        return loaded;
    }

    private long IndexLength()
    {
        try
        {
            var info = new FileInfo(indexPath);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static string Identity(Page page) => $"{page.DownloadId}:{page.cid}";
}
