using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Ricochet.Ftp.Core.Sites;

namespace Ricochet.Ftp.Core.Remote;

/// <summary>
/// S3 and S3-compatible storage (AWS, Cloudflare R2, Backblaze B2, MinIO,
/// Wasabi) through the AWS SDK.
/// </summary>
/// <remarks>
/// <para>
/// S3 has no folders, only keys with slashes in them. This adapter shows
/// common prefixes as folders, makes an empty "name/" object for a new
/// folder, and copies then deletes to rename. With no bucket set on the
/// site, "/" lists the buckets and the first path segment is the bucket.
/// </para>
/// <para>
/// Downloads resume with a byte range. Uploads go up whole in one PUT, which
/// limits a single file to 5 GB.
/// </para>
/// </remarks>
public sealed class S3FileSystem : IRemoteFileSystem
{
    private readonly Site _site;
    private readonly AmazonS3Client _client;

    public S3FileSystem(Site site, string? secretKey)
    {
        _site = site;
        var config = new AmazonS3Config
        {
            ForcePathStyle = site.PathStyle,
            Timeout = TimeSpan.FromMinutes(10),
        };

        if (string.IsNullOrWhiteSpace(site.Host))
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(
                string.IsNullOrWhiteSpace(site.Region) ? "us-east-1" : site.Region);
        }
        else
        {
            var scheme = site.Secure ? "https" : "http";
            var port = site.Port > 0 ? $":{site.Port}" : string.Empty;
            config.ServiceURL = $"{scheme}://{site.Host}{port}";
            config.AuthenticationRegion = string.IsNullOrWhiteSpace(site.Region) ? "us-east-1" : site.Region;
        }

        AWSCredentials credentials = site.Auth == AuthKind.Anonymous
            ? new AnonymousAWSCredentials()
            : new BasicAWSCredentials(site.User, secretKey ?? string.Empty);
        _client = new AmazonS3Client(credentials, config);
    }

    public RemoteCapabilities Capabilities => RemoteCapabilities.ResumeDownload;

    public bool IsConnected { get; private set; }

    public string HomePath => RemotePath.Root;

    private bool HasFixedBucket => !string.IsNullOrWhiteSpace(_site.Bucket);

    public async Task ConnectAsync(CancellationToken cancel)
    {
        // Proves the keys and the endpoint with the cheapest request there is.
        if (HasFixedBucket)
        {
            await _client.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = _site.Bucket,
                MaxKeys = 1,
            }, cancel).ConfigureAwait(false);
        }
        else
        {
            await _client.ListBucketsAsync(cancel).ConfigureAwait(false);
        }
        IsConnected = true;
    }

    public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken cancel)
    {
        var normal = RemotePath.Normalize(path);
        var (bucket, key) = Split(normal);

        if (bucket is null)
        {
            var buckets = await _client.ListBucketsAsync(cancel).ConfigureAwait(false);
            return (buckets.Buckets ?? [])
                .Select(b => new RemoteEntry(
                    b.BucketName, "/" + b.BucketName, RemoteEntryKind.Directory, 0, Stamp(b.CreationDate)))
                .ToList();
        }

        var prefix = key.Length == 0 ? string.Empty : key + "/";
        var result = new List<RemoteEntry>();
        var request = new ListObjectsV2Request { BucketName = bucket, Prefix = prefix, Delimiter = "/" };
        ListObjectsV2Response response;
        do
        {
            response = await _client.ListObjectsV2Async(request, cancel).ConfigureAwait(false);
            foreach (var common in response.CommonPrefixes ?? [])
            {
                var name = common[prefix.Length..].TrimEnd('/');
                if (name.Length == 0) continue;
                result.Add(new RemoteEntry(name, RemotePath.Combine(normal, name), RemoteEntryKind.Directory, 0, null));
            }
            foreach (var item in response.S3Objects ?? [])
            {
                var name = item.Key[prefix.Length..];
                // The placeholder object that marks this folder itself.
                if (name.Length == 0 || name.EndsWith('/')) continue;
                result.Add(new RemoteEntry(
                    name, RemotePath.Combine(normal, name), RemoteEntryKind.File, item.Size ?? 0, Stamp(item.LastModified)));
            }
            request.ContinuationToken = response.NextContinuationToken;
        }
        while (response.IsTruncated == true);

        return result;
    }

    public async Task<RemoteEntry?> StatAsync(string path, CancellationToken cancel)
    {
        var normal = RemotePath.Normalize(path);
        var (bucket, key) = Split(normal);
        if (bucket is null || key.Length == 0)
        {
            return new RemoteEntry(RemotePath.Name(normal), normal, RemoteEntryKind.Directory, 0, null);
        }

        try
        {
            var head = await _client.GetObjectMetadataAsync(bucket, key, cancel).ConfigureAwait(false);
            return new RemoteEntry(
                RemotePath.Name(normal), normal, RemoteEntryKind.File, head.ContentLength, Stamp(head.LastModified));
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // Not an object; it may still be a "folder" with objects under it.
            var probe = await _client.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = bucket,
                Prefix = key + "/",
                MaxKeys = 1,
            }, cancel).ConfigureAwait(false);
            return (probe.KeyCount ?? 0) > 0
                ? new RemoteEntry(RemotePath.Name(normal), normal, RemoteEntryKind.Directory, 0, null)
                : null;
        }
    }

    public async Task UploadAsync(Stream source, string path, bool resume, IProgress<long>? progress, CancellationToken cancel)
    {
        var (bucket, key) = RequireObject(path);
        await using var counted = new ProgressStream(source, progress);
        await _client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = key,
            InputStream = counted,
            AutoCloseStream = false,
        }, cancel).ConfigureAwait(false);
    }

    public async Task DownloadAsync(string path, Stream destination, long offset, IProgress<long>? progress, CancellationToken cancel)
    {
        var (bucket, key) = RequireObject(path);
        var request = new GetObjectRequest { BucketName = bucket, Key = key };
        if (offset > 0) request.ByteRange = new ByteRange($"bytes={offset}-");
        using var response = await _client.GetObjectAsync(request, cancel).ConfigureAwait(false);
        await ProgressStream.CopyAsync(response.ResponseStream, destination, progress, cancel).ConfigureAwait(false);
    }

    public async Task CreateDirectoryAsync(string path, CancellationToken cancel)
    {
        var (bucket, key) = Split(RemotePath.Normalize(path));
        if (bucket is null) throw new IOException("Create buckets in your storage provider's console.");
        if (key.Length == 0) return;
        await _client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = key + "/",
            ContentBody = string.Empty,
        }, cancel).ConfigureAwait(false);
    }

    public async Task DeleteFileAsync(string path, CancellationToken cancel)
    {
        var (bucket, key) = RequireObject(path);
        await _client.DeleteObjectAsync(bucket, key, cancel).ConfigureAwait(false);
    }

    public async Task DeleteDirectoryAsync(string path, CancellationToken cancel)
    {
        var (bucket, key) = Split(RemotePath.Normalize(path));
        if (bucket is null || key.Length == 0) throw new IOException("Buckets can't be deleted from here.");

        var request = new ListObjectsV2Request { BucketName = bucket, Prefix = key + "/" };
        ListObjectsV2Response response;
        do
        {
            response = await _client.ListObjectsV2Async(request, cancel).ConfigureAwait(false);
            var keys = (response.S3Objects ?? []).Select(o => new KeyVersion { Key = o.Key }).ToList();
            if (keys.Count > 0)
            {
                await _client.DeleteObjectsAsync(new DeleteObjectsRequest { BucketName = bucket, Objects = keys }, cancel)
                    .ConfigureAwait(false);
            }
            request.ContinuationToken = response.NextContinuationToken;
        }
        while (response.IsTruncated == true);
    }

    public async Task RenameAsync(string from, string to, CancellationToken cancel)
    {
        var (fromBucket, fromKey) = RequireObject(from);
        var (toBucket, toKey) = RequireObject(to);
        var entry = await StatAsync(from, cancel).ConfigureAwait(false);
        if (entry is { IsDirectory: true })
        {
            throw new IOException("S3 can't rename a folder in one step. Download it and upload it under the new name.");
        }
        await _client.CopyObjectAsync(fromBucket, fromKey, toBucket, toKey, cancel).ConfigureAwait(false);
        await _client.DeleteObjectAsync(fromBucket, fromKey, cancel).ConfigureAwait(false);
    }

    public Task SetModifiedAsync(string path, DateTimeOffset modified, CancellationToken cancel) =>
        // S3 sets LastModified itself on every write.
        Task.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        IsConnected = false;
        return ValueTask.CompletedTask;
    }

    /// <summary>The bucket and the key within it. The bucket is null at the
    /// root of a site with no fixed bucket.</summary>
    internal (string? Bucket, string Key) Split(string normal)
    {
        var trimmed = normal.TrimStart('/');
        if (HasFixedBucket) return (_site.Bucket, trimmed);
        if (trimmed.Length == 0) return (null, string.Empty);
        var cut = trimmed.IndexOf('/');
        return cut < 0 ? (trimmed, string.Empty) : (trimmed[..cut], trimmed[(cut + 1)..]);
    }

    private (string Bucket, string Key) RequireObject(string path)
    {
        var (bucket, key) = Split(RemotePath.Normalize(path));
        if (bucket is null || key.Length == 0) throw new IOException($"{path} isn't a file in a bucket.");
        return (bucket, key);
    }

    private static DateTimeOffset? Stamp(DateTime? value) =>
        value is { } stamp ? new DateTimeOffset(stamp.ToUniversalTime(), TimeSpan.Zero) : null;
}
