using Ricochet.Ftp.Core.Remote;
using Ricochet.Ftp.Core.Security;
using Ricochet.Ftp.Core.Sites;

namespace Ricochet.Ftp.Core.Tests;

public sealed class StorageTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ricochet-tests", Guid.NewGuid().ToString("N"));

    public StorageTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void SitesSurviveARoundTripWithoutTheirSecrets()
    {
        var secrets = new MemoryCredentialStore();
        var path = Path.Combine(_folder, "sites.json");
        var site = new Site
        {
            Name = "Box",
            Protocol = Protocol.Sftp,
            Host = "box.test",
            Port = 2200,
            User = "me",
            Auth = AuthKind.PrivateKey,
            KeyPath = @"C:\keys\id_ed25519",
            Group = "Home",
        };

        new SiteStore(path, secrets).Save(site, "hunter2");

        var reloaded = new SiteStore(path, secrets).All.Single();
        Assert.Equal(site.Id, reloaded.Id);
        Assert.Equal(Protocol.Sftp, reloaded.Protocol);
        Assert.Equal(2200, reloaded.Port);
        Assert.Equal(AuthKind.PrivateKey, reloaded.Auth);
        Assert.Equal("Home", reloaded.Group);
        Assert.DoesNotContain("hunter2", File.ReadAllText(path));
        Assert.Equal("hunter2", secrets.Read(site.SecretTarget)?.Secret);
    }

    [Fact]
    public void DeletingASiteRemovesItsSecret()
    {
        var secrets = new MemoryCredentialStore();
        var store = new SiteStore(Path.Combine(_folder, "sites.json"), secrets);
        var site = new Site { Name = "x", Host = "x" };
        store.Save(site, "pw");

        store.Delete(site.Id);

        Assert.Empty(store.All);
        Assert.Null(secrets.Read(site.SecretTarget));
    }

    [Fact]
    public void AnUnreadableFileIsKeptAsideNotLost()
    {
        var path = Path.Combine(_folder, "sites.json");
        File.WriteAllText(path, "{ not json");

        var store = new SiteStore(path, new MemoryCredentialStore());

        Assert.Empty(store.All);
        Assert.True(File.Exists(path + ".unreadable"));
    }

    [Fact]
    public void MigratesFromTheOldFolderOnce()
    {
        var old = Path.Combine(_folder, "old");
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "sites.json"), "{\"sites\":[]}");
        File.WriteAllText(Path.Combine(old, "known_hosts.json"), "[]");
        var paths = new Ricochet.Ftp.Core.Storage.AppPaths(Path.Combine(_folder, "new"));

        Ricochet.Ftp.Core.Storage.AppPaths.MigrateFrom(old, paths);
        Assert.True(File.Exists(paths.Sites));
        Assert.True(File.Exists(paths.KnownHosts));

        // A second run never overwrites what the new folder already has.
        File.WriteAllText(paths.Sites, "kept");
        Ricochet.Ftp.Core.Storage.AppPaths.MigrateFrom(old, paths);
        Assert.Equal("kept", File.ReadAllText(paths.Sites));
    }

    [Fact]
    public void KnownHostsTrustOnFirstUseAndWarnOnChange()
    {
        var hosts = new KnownHosts(Path.Combine(_folder, "known_hosts.json"));
        var prompt = new ScriptedPrompt(true);

        Assert.True(hosts.Verify(prompt, "box:22", HostKeyKind.Ssh, "ssh-ed25519", "SHA256:aaa"));
        Assert.True(hosts.Verify(prompt, "box:22", HostKeyKind.Ssh, "ssh-ed25519", "SHA256:aaa"));
        Assert.Single(prompt.Asked);
        Assert.False(prompt.Asked[0].IsChanged);

        prompt.Answer = false;
        Assert.False(hosts.Verify(prompt, "box:22", HostKeyKind.Ssh, "ssh-ed25519", "SHA256:bbb"));
        Assert.True(prompt.Asked[1].IsChanged);
        Assert.Equal("SHA256:aaa", prompt.Asked[1].Previous);

        var reloaded = new KnownHosts(Path.Combine(_folder, "known_hosts.json"));
        Assert.Equal("SHA256:aaa", reloaded.Find("box:22", HostKeyKind.Ssh)?.Fingerprint);
    }

    [Fact]
    public void WindowsCredentialManagerRoundTrip()
    {
        if (!OperatingSystem.IsWindows()) return;

        var store = new WindowsCredentialStore();
        var target = $"Ricochet.Ftp/test/{Guid.NewGuid():N}";
        try
        {
            store.Write(target, "tester", "pässwörd with ünicode");
            var read = store.Read(target);
            Assert.Equal("tester", read?.User);
            Assert.Equal("pässwörd with ünicode", read?.Secret);
        }
        finally
        {
            store.Delete(target);
        }
        Assert.Null(store.Read(target));
    }

    [Theory]
    [InlineData("", "/")]
    [InlineData("a/b/", "/a/b")]
    [InlineData("/a/./b/../c", "/a/c")]
    [InlineData(@"\win\style", "/win/style")]
    [InlineData("/../..", "/")]
    public void NormalizesPaths(string input, string expected) => Assert.Equal(expected, RemotePath.Normalize(input));

    [Fact]
    public void SplitsPathsIntoBreadcrumbs()
    {
        var segments = RemotePath.Segments("/var/www/html");
        Assert.Equal(["/", "var", "www", "html"], segments.Select(s => s.Name));
        Assert.Equal("/var/www", segments[2].Path);
        Assert.Equal("/var", RemotePath.Parent("/var/www"));
        Assert.Equal("www/html/x", RemotePath.Relative("/var", "/var/www/html/x"));
    }

    [Fact]
    public void SitesDescribeThemselves()
    {
        Assert.Equal("me@host:990", new Site { Host = "host", User = "me", Encryption = FtpEncryption.Implicit }.Address);
        Assert.Equal("FTPS", new Site { Encryption = FtpEncryption.Implicit }.ProtocolLabel);
        Assert.Equal("data · s3.amazonaws.com", new Site { Protocol = Protocol.S3, Bucket = "data" }.Address);
    }

    private sealed class ScriptedPrompt(bool answer) : IHostTrustPrompt
    {
        public bool Answer { get; set; } = answer;

        public List<HostKeyChallenge> Asked { get; } = [];

        public Task<bool> ConfirmAsync(HostKeyChallenge challenge)
        {
            Asked.Add(challenge);
            return Task.FromResult(Answer);
        }
    }
}
