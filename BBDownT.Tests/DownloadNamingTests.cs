using BBDownT.Core.Entity;
using static BBDownT.Core.Entity.Entity;
using static BBDownT.DownloadNamingProfile;

namespace BBDownT.Tests;

public class DownloadNamingTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(root, true);

    private static VInfo Info(int count = 2, bool pgc = false, string title = "旅行") => new()
    {
        Title = title, IsBangumi = pgc, IsBangumiEnd = true, Pic = "", Desc = "", PubTime = 0,
        PagesInfo = Enumerable.Range(1, count).Select(i =>
            new Page(i, "170001", i.ToString(), "", i == 1 ? "出发" : "海边", 0, 0, ownerName: "小明")).ToList()
    };

    private string Name(DownloadNaming naming, VInfo info, MyOption? option = null, Video? video = null)
    {
        option ??= new MyOption();
        option.WorkDir = root;
        var page = info.PagesInfo.Last();
        var plan = PageDownloadPlan.Create(info, option, [page.index.ToString()], "single", "multi");
        var path = naming.Resolve(option, info, Assert.Single(plan.Pages), video);
        Assert.StartsWith(root + Path.DirectorySeparatorChar, path);
        return Path.GetRelativePath(root, path).Replace('\\', '/');
    }

    [Theory]
    [InlineData(Standard, 1, false, false, "视频/旅行 [BV17x411w7KC]/旅行 [BV17x411w7KC].mp4")]
    [InlineData(Creator, 2, false, false, "小明/视频/旅行 [BV17x411w7KC]/P02 - 海边.mp4")]
    [InlineData(Standard, 1, true, false, "番剧/旅行/01 - 出发.mp4")]
    [InlineData(Standard, 1, true, true, "电影/旅行/旅行.mp4")]
    [InlineData(MediaLibrary, 1, true, true, "Movies/旅行/旅行.mp4")]
    [InlineData(MediaLibrary, 1, false, false, "Movies/旅行/旅行.mp4")]
    [InlineData(MediaLibrary, 2, false, false, "TV Shows/旅行/Season 01/旅行 - S01E02 - 海边.mp4")]
    [InlineData(MediaLibrary, 1, true, false, "TV Shows/旅行/Season 01/旅行 - S01E01 - 出发.mp4")]
    public void UsesSourceNumberEvenWhenSelectedAlone(DownloadNamingProfile profile, int count, bool pgc, bool movie, string expected)
        => Assert.Equal(expected, Name(new(profile, IsMovie: movie), Info(count, pgc)));

    [Theory]
    [InlineData("旅行第2季", "旅行", "02")]
    [InlineData("旅行 第二季", "旅行", "02")]
    [InlineData("旅行 Season 2", "旅行", "02")]
    [InlineData("旅行 2025", "旅行 2025", "01")]
    [InlineData("旅行2", "旅行2", "01")]
    public void OnlyExplicitSeasonSuffixesChangeSeason(string title, string series, string season)
        => Assert.Equal($"TV Shows/{series}/Season {season}/{series} - S{season}E02 - 海边.mp4",
            Name(new(MediaLibrary), Info(2, true, title)));

    [Theory]
    [InlineData(Standard, "合集/游记 [123]/03 - 旅行 [BV17x411w7KC] - P02 - 海边.mp4")]
    [InlineData(Creator, "小明/合集/游记 [123]/03 - 旅行 [BV17x411w7KC] - P02 - 海边.mp4")]
    [InlineData(MediaLibrary, "TV Shows/游记/Season 01/游记 - S01E03 - 旅行 - P02 - 海边.mp4")]
    public void CollectionKeepsBothOrdinals(DownloadNamingProfile profile, string expected)
    {
        var naming = new DownloadNaming(profile, "游记", "123", 3);
        Assert.Equal(expected, Name(naming, Info()));
        Assert.DoesNotContain("P01", Name(naming, Info(1)));
        Assert.NotEqual(expected, Name(naming with { CollectionIndex = 4 }, Info()));
    }

    [Theory]
    [InlineData(Standard)]
    [InlineData(Creator)]
    [InlineData(MediaLibrary)]
    public void StandaloneExtrasKeepTheSameLongStem(DownloadNamingProfile profile)
    {
        var text = string.Concat(Enumerable.Repeat("旅行🌊", 100));
        var info = Info(title: text);
        info.PagesInfo.Last().title = text;
        var naming = new DownloadNaming(profile, text, "123", 7);
        var video = new Video { id = "16", codecs = "AVC", dfn = "", baseUrl = "" };
        var full = Name(naming, info, new() { RequiredQuality = "16", EncodingPriority = "avc" }, video);
        Assert.True(OutputNameLimit.Fits(full));
        Assert.EndsWith(" [q16 AVC].mp4", full);
        Assert.DoesNotContain("�", full);
        foreach (var extra in new MyOption[] { new() { AudioOnly = true }, new() { CoverOnly = true },
            new() { DanmakuOnly = true }, new() { SubOnly = true } })
        {
            extra.EncodingPriority = "avc";
            extra.RequiredQuality = "16";
            Assert.Equal(full.Replace(" [q16 AVC]", ""), Name(naming, info, extra, extra.SubOnly ? null : video));
        }
        video.codecs = "HEVC";
        Assert.NotEqual(full, Name(naming, info, new() { RequiredQuality = "16" }, video));
    }

    [Fact]
    public void CleansMetadataAndKeepsPartOptionsIsolated()
    {
        var info = Info(title: "../../<ownerName>");
        info.PagesInfo.Last().ownerName = "CON";
        var option = new MyOption { Naming = new(Creator, "..", @"..\..\x", 3) };
        var part = option.ForDownloadPart("other", default);
        var name = Name(part.Naming!, info, part);
        Assert.StartsWith("CON_/合集/未命名合集 [.._.._x]/", name);
        Assert.DoesNotContain("<", name);
        Assert.Null(new MyOption().Naming);
        Assert.Same(option.Naming, part.Naming);
        info.PagesInfo.Last().ownerName = null;
        Assert.Equal(Name(new(Standard), info), Name(new(Creator), info));
    }

    [Theory]
    [InlineData(0, "旅行.mp4")]
    [InlineData(1, "旅行 [q16 AVC].mp4")]
    [InlineData(2, "旅行.mp4")]
    public void LibrarySubtitlesRequireOneMatchingOwnedVersion(int versions, string expected)
    {
        var info = Info(1);
        var page = info.PagesInfo.Single();
        var ownership = new OutputOwnership(Path.Combine(root, "index"));
        var naming = new DownloadNaming(MediaLibrary);
        var option = new MyOption { SubOnly = true, OutputOwnership = ownership, EncodingPriority = "avc" };
        var directory = Path.Combine(root, "Movies", "旅行");
        Directory.CreateDirectory(directory);
        void Add(string file, Page? owner)
        {
            var path = Path.Combine(directory, file);
            File.WriteAllText(path, "video");
            if (owner != null) ownership.Record(path, owner);
        }
        Add("旅行 [q80 AVC].mp4", null);
        Add("旅行 [q80 HEVC].mp4", Info().PagesInfo.Last());
        Add("旅行 后记.mp4", page);
        Add("旅行 [trailer].mp4", page);
        Add("../../旅行 [q64 AVC].mp4", page);
        ownership.Record(Path.Combine(directory, "旅行 [q120 HEVC].mp4"), page);
        if (versions > 0) Add("旅行 [q16 AVC].mp4", page);
        if (versions > 1) Add("旅行 [q32 HEVC].mp4", page);
        Assert.Equal("Movies/旅行/" + expected, Name(naming, info, option));
        Assert.Equal("Movies/旅行/旅行.mp4", Name(naming, info, new() { CoverOnly = true, OutputOwnership = ownership }));
    }

    [Fact]
    public async Task PreservesUnindexedFilesAndReusesOwnedMedia()
    {
        var info = Info(1);
        var page = info.PagesInfo.Single();
        var path = Path.GetFullPath(Name(new(MediaLibrary), info), root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "existing");
        var ownership = new OutputOwnership(Path.Combine(root, "index"));
        Task<OutputOwnership.Reservation> Reserve() => ownership.ReserveAsync(path, page, false, default, root, [], true);
        using (var alternate = await Reserve()) Assert.NotEqual(path, alternate.SavePath);
        Assert.Equal("existing", await File.ReadAllTextAsync(path));
        ownership.Record(path, page);
        using var cached = await Reserve();
        Assert.Equal(path, cached.SavePath);
    }
}
