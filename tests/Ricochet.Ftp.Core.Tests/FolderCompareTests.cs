using Ricochet.Ftp.Core.Sync;

namespace Ricochet.Ftp.Core.Tests;

public sealed class FolderCompareTests
{
    private static readonly DateTimeOffset T = new(2025, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static TreeEntry File(string path, long size, int secondsAfter = 0) =>
        new(path, false, size, T.AddSeconds(secondsAfter));

    private static TreeEntry Dir(string path) => new(path, true, 0, null);

    private static readonly TreeEntry[] Local =
    [
        File("same.txt", 10),
        File("local-only.txt", 5),
        File("newer-here.txt", 7, 60),
        File("newer-there.txt", 7),
        File("tiny-skew.txt", 9, 1),
        File("size-changed.txt", 12),
        Dir("assets"),
        File("assets/logo.png", 100),
    ];

    private static readonly TreeEntry[] Remote =
    [
        File("same.txt", 10),
        File("remote-only.txt", 3),
        File("newer-here.txt", 7),
        File("newer-there.txt", 7, 60),
        File("tiny-skew.txt", 9),
        File("size-changed.txt", 11),
        Dir("assets"),
        File("assets/logo.png", 100),
        Dir("old"),
        File("old/a.txt", 1),
        File("old/b.txt", 1),
    ];

    private static Dictionary<string, SyncPlanItem> PlanFor(SyncDirection direction) =>
        FolderCompare.Plan(Local, Remote, direction).ToDictionary(i => i.RelativePath);

    [Fact]
    public void ClassifiesEachFile()
    {
        var plan = PlanFor(SyncDirection.Upload);

        Assert.False(plan.ContainsKey("same.txt"));
        Assert.False(plan.ContainsKey("tiny-skew.txt"));
        Assert.False(plan.ContainsKey("assets"));
        Assert.Equal(CompareStatus.OnlyLocal, plan["local-only.txt"].Status);
        Assert.Equal(CompareStatus.OnlyRemote, plan["remote-only.txt"].Status);
        Assert.Equal(CompareStatus.LocalNewer, plan["newer-here.txt"].Status);
        Assert.Equal(CompareStatus.RemoteNewer, plan["newer-there.txt"].Status);
        Assert.Equal(CompareStatus.Different, plan["size-changed.txt"].Status);
    }

    [Fact]
    public void UploadNeverDeletesOrOverwritesNewerRemoteFiles()
    {
        var plan = PlanFor(SyncDirection.Upload);

        Assert.Equal(SyncAction.Upload, plan["local-only.txt"].Action);
        Assert.Equal(SyncAction.Upload, plan["newer-here.txt"].Action);
        Assert.Equal(SyncAction.Upload, plan["size-changed.txt"].Action);
        Assert.Equal(SyncAction.None, plan["newer-there.txt"].Action);
        Assert.Equal(SyncAction.None, plan["remote-only.txt"].Action);
        Assert.DoesNotContain(plan.Values, i => i.Action is SyncAction.DeleteRemote or SyncAction.DeleteLocal);
    }

    [Fact]
    public void DownloadIsTheMirrorImage()
    {
        var plan = PlanFor(SyncDirection.Download);

        Assert.Equal(SyncAction.Download, plan["remote-only.txt"].Action);
        Assert.Equal(SyncAction.Download, plan["newer-there.txt"].Action);
        Assert.Equal(SyncAction.None, plan["newer-here.txt"].Action);
        Assert.Equal(SyncAction.None, plan["local-only.txt"].Action);
    }

    [Fact]
    public void MirrorUploadDeletesRemoteExtrasAndCollapsesDeletedFolders()
    {
        var plan = PlanFor(SyncDirection.MirrorUpload);

        Assert.Equal(SyncAction.DeleteRemote, plan["remote-only.txt"].Action);
        Assert.Equal(SyncAction.DeleteRemote, plan["old"].Action);
        Assert.False(plan.ContainsKey("old/a.txt"));
        Assert.Equal(SyncAction.Upload, plan["newer-there.txt"].Action);
    }

    [Fact]
    public void MirrorDownloadDeletesLocalExtras()
    {
        var plan = PlanFor(SyncDirection.MirrorDownload);

        Assert.Equal(SyncAction.DeleteLocal, plan["local-only.txt"].Action);
        Assert.Equal(SyncAction.Download, plan["newer-here.txt"].Action);
    }

    [Fact]
    public void MissingTimesFallBackToSize()
    {
        var local = new[] { new TreeEntry("a", false, 10, null), new TreeEntry("b", false, 10, null) };
        var remote = new[] { new TreeEntry("a", false, 10, T), new TreeEntry("b", false, 11, T) };

        var plan = FolderCompare.Plan(local, remote, SyncDirection.Upload).ToDictionary(i => i.RelativePath);

        Assert.False(plan.ContainsKey("a"));
        Assert.Equal(CompareStatus.Different, plan["b"].Status);
    }

    [Fact]
    public void FileAgainstFolderIsLeftForTheUser()
    {
        var plan = FolderCompare.Plan([File("x", 1)], [Dir("x")], SyncDirection.MirrorUpload);

        Assert.Equal(SyncAction.None, Assert.Single(plan).Action);
    }

    [Fact]
    public async Task WalksARemoteTree()
    {
        var server = new MemoryServer();
        server.AddFile("/www/index.html", new byte[3]);
        server.AddFile("/www/css/site.css", new byte[4]);
        server.AddFile("/www/.env", new byte[1]);
        var fs = new MemoryFileSystem(server);

        var all = await FolderCompare.WalkRemoteAsync(fs, "/www", null, CancellationToken.None);
        var visible = await FolderCompare.WalkRemoteAsync(fs, "/www", null, CancellationToken.None, includeHidden: false);

        Assert.Equal(
            [".env", "css", "css/site.css", "index.html"],
            all.Select(e => e.RelativePath).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(visible, e => e.RelativePath == ".env");
    }
}
