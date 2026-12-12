using System;
using System.IO;
using System.Text.RegularExpressions;
using BBDownT.Core.Entity;
using static BBDownT.Core.Entity.Entity;

namespace BBDownT;

public enum DownloadNamingProfile
{
    Standard = 0,
    Creator = 1,
    MediaLibrary = 2,
    Legacy = 3
}

// Immutable per request. A null naming policy keeps the existing template and cache lookup.
internal sealed partial record DownloadNaming(DownloadNamingProfile Profile, string? CollectionTitle = null,
    string? CollectionId = null, int? CollectionIndex = null, bool IsMovie = false)
{
    internal string Resolve(MyOption option, VInfo info, Page page, Video? video)
    {
        var title = Part(info.Title, "未命名视频");
        var episode = Part(page.title, $"第{page.index}集");
        var multi = info.PagesInfo.Count > 1 || page.index > 1;
        var collection = !IsMovie && !info.IsBangumi &&
            (CollectionIndex > 0 || !string.IsNullOrWhiteSpace(CollectionTitle) || !string.IsNullOrWhiteSpace(CollectionId));
        var series = collection ? Part(CollectionTitle, "未命名合集") : title;
        var number = collection && CollectionIndex > 0 ? CollectionIndex.Value : page.index;
        var season = 1;
        if (Profile == DownloadNamingProfile.MediaLibrary && info.IsBangumi && !IsMovie)
        {
            var raw = info.Title.Trim();
            var match = SeasonSuffix().Match(raw);
            if (match.Success && match.Index > 0)
            {
                series = Part(raw[..match.Index], title);
                var value = match.Groups["number"].Value;
                season = int.TryParse(value, out var parsed) ? parsed
                    : "一二三四五六七八九十".IndexOf(value, StringComparison.Ordinal) + 1;
            }
        }
        var version = VersionSuffix(option, video);
        var library = Profile == DownloadNamingProfile.MediaLibrary;
        var owner = !string.IsNullOrWhiteSpace(page.ownerName) ? page.ownerName
            : !string.IsNullOrWhiteSpace(page.ownerMid) ? $"UID{page.ownerMid}" : null;
        var prefix = Profile == DownloadNamingProfile.Creator && owner != null ? Part(owner, "未知UP主") + "/" : "";
        var id = Part(page.bvid, page.DownloadId, 32);
        var collectionTag = string.IsNullOrWhiteSpace(CollectionId) ? "" : $" [{Part(CollectionId, "_", 32)}]";

        // Fit only the leaf. Directory names must stay identical across episodes and versions.
        string Output(string directory, Func<int, string> stem)
        {
            // Reserve the maximum UTF-8 size of " [q{quality} {codec}]" even on standalone extras.
            const int versionBytes = 5 + 12 + 24;
            var file = OutputNameLimit.Fit(stem, OutputNameLimit.MaxFileNameBytes - versionBytes - 4,
                title, episode, series) + version + ".mp4";
            var path = OutputPathPolicy.Resolve(prefix + directory + "/" + file, option.WorkDir);
            return library && option.SubOnly ? SubtitleTarget(option, page, path) : path;
        }

        if (IsMovie || (library && !collection && !info.IsBangumi && !multi))
            return Output((library ? "Movies/" : "电影/") + title,
                cap => OutputNameLimit.Shorten(title, cap) + (multi ? $" - Part{page.index:00}" : ""));

        if (library)
            return Output($"TV Shows/{series}/Season {season:00}", cap =>
            {
                var part = OutputNameLimit.Shorten(episode, cap);
                var label = collection ? OutputNameLimit.Shorten(title, cap) + (multi ? $" - P{page.index:00} - {part}" : "") : part;
                return $"{OutputNameLimit.Shorten(series, cap)} - S{season:00}E{number:00} - {label}";
            });

        if (collection)
            return Output($"合集/{series}{collectionTag}", cap =>
                $"{number:00} - {OutputNameLimit.Shorten(title, cap)} [{id}]" +
                (multi ? $" - P{page.index:00} - {OutputNameLimit.Shorten(episode, cap)}" : ""));

        if (info.IsBangumi)
            return Output($"番剧/{title}", cap => $"{page.index:00} - {OutputNameLimit.Shorten(episode, cap)}");

        return Output($"视频/{title} [{id}]", cap => multi
            ? $"P{page.index:00} - {OutputNameLimit.Shorten(episode, cap)}"
            : $"{OutputNameLimit.Shorten(title, cap)} [{id}]");
    }

    [GeneratedRegex(@"(?:第\s*(?<number>0?[1-9]|[1-9][0-9]|[一二三四五六七八九十])\s*季|\bSeason\s+(?<number>0?[1-9]|[1-9][0-9]))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SeasonSuffix();

    private static string SubtitleTarget(MyOption option, Page page, string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        string? match = null;
        foreach (var candidate in option.OutputOwnership.IndexedVideos(page, Path.GetDirectoryName(path)!))
        {
            var name = Path.GetFileNameWithoutExtension(candidate);
            if (!name.StartsWith(stem, OutputPathPolicy.PathComparison)
                || !VersionEnding().IsMatch(name[stem.Length..])
                || !OutputNameLimit.Fits(Path.GetFileName(candidate))) continue;
            try
            {
                OutputPathPolicy.ResolveArtifact(candidate, option.WorkDir);
                if (!Program.IsUsableArtifact(candidate)) continue;
            }
            catch (ArgumentException) { continue; }
            if (match is not null) return path;
            match = candidate;
        }
        return match ?? path;
    }

    [GeneratedRegex(@"^(?: \[(?:q[0-9]{1,12}(?: [A-Za-z0-9.-]{1,24})?|AVC|AV1|HEVC|UNKNOWN)\])?(?: \[(?:BV[A-Za-z0-9]+|intl_[0-9]+)(?: P[0-9]+)?\](?: \([0-9]+\))?)?$", RegexOptions.CultureInvariant)]
    private static partial Regex VersionEnding();

    private static string VersionSuffix(MyOption option, Video? video)
    {
        if (option.AudioOnly || option.SubOnly || option.CoverOnly || option.DanmakuOnly) return "";
        var quality = option.RequiredQuality;
        if (string.IsNullOrWhiteSpace(quality) && string.IsNullOrWhiteSpace(option.EncodingPriority)) return "";
        var codec = video?.codecs ?? option.EncodingPriority;
        var label = string.IsNullOrWhiteSpace(quality) ? "" : "q" + Part(quality, "_", 12);
        if (!string.IsNullOrWhiteSpace(codec)) label = (label + " " + Part(codec, "_", 24)).TrimStart();
        return $" [{label}]";
    }

    private static string Part(string? value, string fallback, int limit = 180)
    {
        var clean = Program.CleanNamePart(value ?? "");
        if (clean.Length == 0) clean = Program.CleanNamePart(fallback);
        var part = Program.CleanNamePart(OutputNameLimit.Shorten(clean, limit));
        return part.Length == 0 ? "_" : part;
    }
}
