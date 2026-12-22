using MsSqlOperator.Services.S3;

namespace MsSqlOperator.Tests.Fakes;

/// <summary>Hand-written fake for <see cref="IS3Client"/>: records writes and serves configurable reads.</summary>
public sealed class FakeS3Client : FakeBase, IS3Client
{
    public readonly List<(string Key, byte[] Content)> PutCalls = [];
    public readonly List<string> GetKeys = [];
    public readonly List<string> ExistsKeys = [];
    public readonly List<string> ListPrefixes = [];

    public byte[] GetObjectResult { get; set; } = [];
    public bool ObjectExistsResult { get; set; }
    /// <summary>The next answers of ObjectExistsAsync; then <see cref="ObjectExistsResult"/>.</summary>
    public readonly Queue<bool> ObjectExistsSequence = [];
    public List<string> ListObjectsResult { get; set; } = [];
    public Exception? PutThrows { get; set; }

    public Task PutObjectAsync(S3ConnectionInfo connection, string key, byte[] content, CancellationToken ct = default)
        => Reply([key], () =>
        {
            PutCalls.Add((key, content));
            if (PutThrows is not null)
                throw PutThrows;
        }, ct);

    public Task<byte[]> GetObjectAsync(S3ConnectionInfo connection, string key, CancellationToken ct = default)
        => Reply<byte[]>([key], () =>
        {
            GetKeys.Add(key);
            return GetObjectResult;
        }, ct);

    public Task<bool> ObjectExistsAsync(S3ConnectionInfo connection, string key, CancellationToken ct = default)
        => Reply<bool>([key], () =>
        {
            ExistsKeys.Add(key);
            return ObjectExistsSequence.TryDequeue(out var next) ? next : ObjectExistsResult;
        }, ct);

}
