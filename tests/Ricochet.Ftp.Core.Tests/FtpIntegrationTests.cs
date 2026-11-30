using Ricochet.Ftp.Core.Remote;
using Ricochet.Ftp.Core.Security;
using Ricochet.Ftp.Core.Sites;
using Ricochet.Ftp.Core.Sync;
using Ricochet.Ftp.Core.Transfers;

namespace Ricochet.Ftp.Core.Tests;

/// <summary>
/// The real FTP adapter against a real server.
/// </summary>
/// <remarks>
/// Skipped unless <c>RICOCHET_FTP_IT</c> is set to "host:port:user:password"
/// for a scratch server whose root this test may write to, for example a
/// local ftp-srv or vsftpd. CI doesn't run these.
/// </remarks>
public sealed class FtpIntegrationTests : IAsyncLifetime
{
    private static readonly string? Config = Environment.GetEnvironmentVariable("RICOCHET_FTP_IT");
    private readonly string _local = Path.Combine(Path.GetTempPath(), "ricochet-it", Guid.NewGuid().ToString("N"));
    private readonly string _remote = "/it-" + Guid.NewGuid().ToString("N")[..8];
    private Site _site = null!;
    private MemoryCredentialStore _secrets = null!;
    private RemoteFileSystemFactory _factory = null!;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_local);
        if (Config is null) return Task.CompletedTask;
        var parts = Config.Split(':', 4);
        _site = new Site
        {
            Name = "it",
            Host = parts[0],
            Port = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture),
            User = parts[2],
            Encryption = FtpEncryption.None,
        };
        _secrets = new MemoryCredentialStore();
        _secrets.Write(_site.SecretTarget, _site.User, parts[3]);
        _factory = new RemoteFileSystemFactory(
            _secrets, new KnownHosts(Path.Combine(_local, "known.json")), new Refuse());
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (Config is not null)
        {
            await using var fs = _factory.Create(_site);
            await fs.ConnectAsync(CancellationToken.None);
            if (await fs.StatAsync(_remote, CancellationToken.None) is not null)
            {
                await fs.DeleteDirectoryAsync(_remote, CancellationToken.None);
            }
        }
        Directory.Delete(_local, recursive: true);
    }

    [Fact]
    public async Task ListsUploadsResumesRenamesAndDeletes()
    {
        if (Config is null) return;

        await using var fs = _factory.Create(_site);
        await fs.ConnectAsync(CancellationToken.None);
        Assert.True(fs.IsConnected);

        await fs.CreateDirectoryAsync(_remote + "/nested/deeper", CancellationToken.None);
        Assert.True((await fs.StatAsync(_remote + "/nested/deeper", CancellationToken.None))?.IsDirectory);

        var data = new byte[700_000];
        new Random(7).NextBytes(data);
        using (var source = new MemoryStream(data))
        {
            await fs.UploadAsync(source, _remote + "/blob.bin", resume: false, null, CancellationToken.None);
        }

        var listing = await fs.ListAsync(_remote, CancellationToken.None);
        Assert.Contains(listing, e => e.Name == "blob.bin" && e.Size == data.Length);
        Assert.Contains(listing, e => e.Name == "nested" && e.IsDirectory);

        // Download the second half only, as a resumed download would.
        using (var tail = new MemoryStream())
        {
            await fs.DownloadAsync(_remote + "/blob.bin", tail, 400_000, null, CancellationToken.None);
            Assert.Equal(data[400_000..], tail.ToArray());
        }

        await fs.RenameAsync(_remote + "/blob.bin", _remote + "/renamed.bin", CancellationToken.None);
        Assert.Null(await fs.StatAsync(_remote + "/blob.bin", CancellationToken.None));
        Assert.Equal(data.Length, (await fs.StatAsync(_remote + "/renamed.bin", CancellationToken.None))?.Size);

        await fs.DeleteFileAsync(_remote + "/renamed.bin", CancellationToken.None);
        Assert.Null(await fs.StatAsync(_remote + "/renamed.bin", CancellationToken.None));
    }

    [Fact]
    public async Task QueueAndSyncRoundTripAFolder()
    {
        if (Config is null) return;

        var tree = Path.Combine(_local, "site");
        Directory.CreateDirectory(Path.Combine(tree, "css"));
        await File.WriteAllTextAsync(Path.Combine(tree, "index.html"), "<h1>hi</h1>");
        await File.WriteAllTextAsync(Path.Combine(tree, "css", "site.css"), "body{}");

        await using var pool = new ConnectionPool(_factory);
        await using var queue = new TransferQueue(pool);
        queue.Start();

        queue.Enqueue(new TransferRequest(_site, TransferDirection.Upload, tree, _remote + "/site", IsDirectory: true));
        await queue.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.All(queue.Items, item => Assert.Equal(TransferState.Done, item.State));

        // After uploading, a compare should find nothing to do.
        var fs = await pool.RentAsync(_site, CancellationToken.None);
        var remote = await FolderCompare.WalkRemoteAsync(fs, _remote + "/site", null, CancellationToken.None);
        pool.Return(_site, fs);
        var plan = FolderCompare.Plan(FolderCompare.WalkLocal(tree), remote, SyncDirection.Upload, TimeSpan.FromMinutes(1));
        Assert.Empty(plan);

        var back = Path.Combine(_local, "back");
        queue.Enqueue(new TransferRequest(_site, TransferDirection.Download, back, _remote + "/site", IsDirectory: true));
        await queue.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal("body{}", await File.ReadAllTextAsync(Path.Combine(back, "css", "site.css")));
    }

    private sealed class Refuse : IHostTrustPrompt
    {
        public Task<bool> ConfirmAsync(HostKeyChallenge challenge) => Task.FromResult(false);
    }
}
