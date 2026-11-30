using Ricochet.Ftp.Core.Remote;
using Ricochet.Ftp.Core.Sites;
using Ricochet.Ftp.Core.Transfers;

namespace Ricochet.Ftp.Core.Tests;

public sealed class TransferQueueTests : IAsyncLifetime
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ricochet-tests", Guid.NewGuid().ToString("N"));
    private readonly MemoryServer _server = new();
    private readonly Site _site = new() { Name = "test", Host = "memory" };
    private ConnectionPool _pool = null!;
    private TransferQueue _queue = null!;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_folder);
        _pool = new ConnectionPool(new MemoryFactory(_server));
        _queue = new TransferQueue(_pool) { RetryDelay = _ => TimeSpan.FromMilliseconds(10) };
        _queue.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _queue.DisposeAsync();
        await _pool.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    private string LocalFile(string name, int size)
    {
        var path = Path.Combine(_folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var data = new byte[size];
        new Random(size).NextBytes(data);
        File.WriteAllBytes(path, data);
        return path;
    }

    [Fact]
    public async Task UploadsAFile()
    {
        var path = LocalFile("a.bin", 300_000);
        var item = _queue.Enqueue(new TransferRequest(_site, TransferDirection.Upload, path, "/up/a.bin"));
        await _queue.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(TransferState.Done, item.State);
        Assert.Equal(File.ReadAllBytes(path), _server.Files["/up/a.bin"].Data);
        Assert.Equal(1.0, item.Fraction);
    }

    [Fact]
    public async Task DownloadsAFileAndKeepsItsDate()
    {
        var stamp = new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.Zero);
        _server.AddFile("/docs/b.txt", "hello"u8.ToArray(), stamp);
        var target = Path.Combine(_folder, "down", "b.txt");

        var item = _queue.Enqueue(new TransferRequest(_site, TransferDirection.Download, target, "/docs/b.txt"));
        await _queue.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(TransferState.Done, item.State);
        Assert.Equal("hello", File.ReadAllText(target));
        Assert.Equal(stamp.UtcDateTime, File.GetLastWriteTimeUtc(target));
    }

    [Fact]
    public async Task ExpandsFoldersBothWays()
    {
        LocalFile(Path.Combine("tree", "one.txt"), 10);
        LocalFile(Path.Combine("tree", "sub", "two.txt"), 20);

        _queue.Enqueue(new TransferRequest(_site, TransferDirection.Upload, Path.Combine(_folder, "tree"), "/site", IsDirectory: true));
        await _queue.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(_server.Files.ContainsKey("/site/one.txt"));
        Assert.True(_server.Files.ContainsKey("/site/sub/two.txt"));

        var back = Path.Combine(_folder, "back");
        _queue.Enqueue(new TransferRequest(_site, TransferDirection.Download, back, "/site", IsDirectory: true));
        await _queue.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(20, new FileInfo(Path.Combine(back, "sub", "two.txt")).Length);
        Assert.All(_queue.Items, item => Assert.Equal(TransferState.Done, item.State));
    }

    [Fact]
    public async Task RetriesADroppedConnectionAndSucceeds()
    {
        var path = LocalFile("retry.bin", 1000);
        _server.FailNextTransfers = 2;

        var item = _queue.Enqueue(new TransferRequest(_site, TransferDirection.Upload, path, "/retry.bin"));
        await _queue.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(TransferState.Done, item.State);
        Assert.Equal(2, item.Attempts);
    }

    [Fact]
    public async Task GivesUpAfterMaxAttempts()
    {
        var path = LocalFile("fail.bin", 1000);
        _server.FailNextTransfers = 10;

        var item = _queue.Enqueue(new TransferRequest(_site, TransferDirection.Upload, path, "/fail.bin"));
        await _queue.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(TransferState.Failed, item.State);
        Assert.Equal(3, item.Attempts);
        Assert.Contains("dropped", item.Error);
    }

    [Fact]
    public async Task MissingLocalFileFailsWithoutRetrying()
    {
        var item = _queue.Enqueue(new TransferRequest(_site, TransferDirection.Upload, Path.Combine(_folder, "nope"), "/nope"));
        await _queue.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(TransferState.Failed, item.State);
        Assert.Equal(1, item.Attempts);
    }

    [Fact]
    public async Task PauseThenResumeContinuesFromTheOffset()
    {
        var path = LocalFile("big.bin", 2_000_000);
        _server.ChunkDelay = TimeSpan.FromMilliseconds(20);

        var item = _queue.Enqueue(new TransferRequest(_site, TransferDirection.Upload, path, "/big.bin"));
        while (item.Transferred < 200_000) await Task.Delay(10);
        _queue.Pause(item);
        while (item.State != TransferState.Paused) await Task.Delay(10);

        // The memory server only keeps a file once its upload completes, so
        // fake a partial file of what was "sent" to resume onto.
        var sent = (int)item.Transferred;
        _server.AddFile("/big.bin", File.ReadAllBytes(path)[..sent]);

        _server.ChunkDelay = TimeSpan.Zero;
        _queue.Resume(item);
        await _queue.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(TransferState.Done, item.State);
        Assert.Equal(File.ReadAllBytes(path), _server.Files["/big.bin"].Data);
    }

    [Fact]
    public async Task CancelStopsARunningTransfer()
    {
        var path = LocalFile("cancel.bin", 2_000_000);
        _server.ChunkDelay = TimeSpan.FromMilliseconds(20);

        var item = _queue.Enqueue(new TransferRequest(_site, TransferDirection.Upload, path, "/cancel.bin"));
        while (item.State != TransferState.Running) await Task.Delay(5);
        _queue.Cancel(item);
        await _queue.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(TransferState.Cancelled, item.State);
        Assert.False(_server.Files.ContainsKey("/cancel.bin"));
    }

    [Fact]
    public async Task SkipPolicyLeavesExistingFile()
    {
        _server.AddFile("/keep.txt", "old"u8.ToArray());
        var path = LocalFile("keep.txt", 50);

        var item = _queue.Enqueue(new TransferRequest(_site, TransferDirection.Upload, path, "/keep.txt", Policy: ConflictPolicy.Skip));
        await _queue.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(TransferState.Skipped, item.State);
        Assert.Equal("old"u8.ToArray(), _server.Files["/keep.txt"].Data);
    }

    [Fact]
    public async Task RenamePolicyPicksAFreeName()
    {
        _server.AddFile("/r/report.pdf", "old"u8.ToArray());
        var path = LocalFile("report.pdf", 50);

        var item = _queue.Enqueue(new TransferRequest(_site, TransferDirection.Upload, path, "/r/report.pdf", Policy: ConflictPolicy.Rename));
        await _queue.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("/r/report (1).pdf", item.RemotePath);
        Assert.Equal(50, _server.Files["/r/report (1).pdf"].Data.Length);
    }

    [Fact]
    public async Task AskWithApplyToAllIsAskedOnce()
    {
        var asked = 0;
        _queue.AskConflict = _ =>
        {
            Interlocked.Increment(ref asked);
            return Task.FromResult(new ConflictAnswer(ConflictPolicy.Overwrite, ApplyToAll: true));
        };

        var requests = new List<TransferRequest>();
        for (var i = 0; i < 5; i++)
        {
            _server.AddFile($"/many/{i}.txt", "old"u8.ToArray());
            requests.Add(new TransferRequest(_site, TransferDirection.Upload, LocalFile($"{i}.txt", 10 + i), $"/many/{i}.txt"));
        }
        _queue.EnqueueMany(requests);
        await _queue.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, asked);
        Assert.All(Enumerable.Range(0, 5), i => Assert.Equal(10 + i, _server.Files[$"/many/{i}.txt"].Data.Length));
    }

    [Fact]
    public async Task ReusesConnections()
    {
        _queue.Parallelism = 1;
        var requests = Enumerable.Range(0, 6)
            .Select(i => new TransferRequest(_site, TransferDirection.Upload, LocalFile($"c{i}.txt", 5), $"/c/{i}.txt"));
        _queue.EnqueueMany(requests);
        await _queue.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, _server.Connections);
    }

    [Theory]
    [InlineData(ConflictPolicy.OverwriteIfNewer, 100, 200, false, ConflictPolicy.Overwrite)]
    [InlineData(ConflictPolicy.OverwriteIfNewer, 200, 100, false, ConflictPolicy.Skip)]
    [InlineData(ConflictPolicy.OverwriteIfNewer, 200, 201, false, ConflictPolicy.Skip)]
    [InlineData(ConflictPolicy.Resume, 0, 0, false, ConflictPolicy.Overwrite)]
    [InlineData(ConflictPolicy.Resume, 0, 0, true, ConflictPolicy.Resume)]
    public void ResolvesPolicies(ConflictPolicy policy, int existingSeconds, int incomingSeconds, bool canResume, ConflictPolicy expected)
    {
        var epoch = DateTimeOffset.UnixEpoch;
        Assert.Equal(expected, TransferQueue.Resolve(
            policy, epoch.AddSeconds(existingSeconds), epoch.AddSeconds(incomingSeconds), canResume));
    }

    [Theory]
    [InlineData("report.pdf", "report (2).pdf")]
    [InlineData("README", "README (2)")]
    [InlineData(".htaccess", ".htaccess (2)")]
    [InlineData("archive.tar.gz", "archive.tar (2).gz")]
    public void NumbersNames(string name, string expected) => Assert.Equal(expected, TransferQueue.Numbered(name, 2));

    [Fact]
    public void MakesRemoteNamesSafeForWindows() =>
        Assert.Equal("what_ is_this_", TransferQueue.LocalSafe("what? is:this*"));
}
