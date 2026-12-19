using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace OpsAgent.Shared;

public sealed record Stored<T>(T Value, string ETag);

/// <summary>Someone else created or changed the item first.</summary>
public sealed class StoreConflictException(string key) : Exception($"'{key}' was changed by another request.");

/// <summary>
/// Small JSON documents with optimistic concurrency. State lives here, never in process
/// memory, because Container Apps can run several replicas and restart them at any time.
/// </summary>
public interface IJsonStore
{
    Task<Stored<T>?> GetAsync<T>(string key, CancellationToken ct);

    /// <summary>With no etag the item must not exist yet. Otherwise it must still match the etag.</summary>
    Task<string> PutAsync<T>(string key, T value, string? etag, CancellationToken ct);

    Task DeleteAsync(string key, CancellationToken ct);

    /// <summary>Keys that start with the prefix, in alphabetical order.</summary>
    IAsyncEnumerable<string> ListAsync(string prefix, CancellationToken ct);

    Task CheckAsync(CancellationToken ct);
}

/// <summary>Development and tests only: everything is lost on restart.</summary>
public sealed class InMemoryJsonStore(JsonSerializerOptions json) : IJsonStore
{
    private readonly ConcurrentDictionary<string, (string Json, string ETag)> _items = new();
    private readonly Lock _gate = new();

    public Task<Stored<T>?> GetAsync<T>(string key, CancellationToken ct) => Task.FromResult(
        _items.TryGetValue(key, out var item) ? new Stored<T>(JsonSerializer.Deserialize<T>(item.Json, json)!, item.ETag) : null);

    public Task<string> PutAsync<T>(string key, T value, string? etag, CancellationToken ct)
    {
        var text = JsonSerializer.Serialize(value, json);
        lock (_gate)
        {
            var current = _items.TryGetValue(key, out var item) ? item.ETag : null;
            if (current != etag) throw new StoreConflictException(key);
            var next = Guid.NewGuid().ToString("N");
            _items[key] = (text, next);
            return Task.FromResult(next);
        }
    }

    public Task DeleteAsync(string key, CancellationToken ct)
    {
        _items.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<string> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        foreach (var key in _items.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal)) yield return key;
    }

    public Task CheckAsync(CancellationToken ct) => Task.CompletedTask;
}

public sealed class BlobJsonStore(BlobContainerClient container, JsonSerializerOptions json) : IJsonStore
{
    public async Task<Stored<T>?> GetAsync<T>(string key, CancellationToken ct)
    {
        try
        {
            var result = (await container.GetBlobClient(key).DownloadContentAsync(ct)).Value;
            return new Stored<T>(JsonSerializer.Deserialize<T>(result.Content, json)!, result.Details.ETag.ToString());
        }
        catch (RequestFailedException ex) when (ex.ErrorCode == BlobErrorCode.BlobNotFound) { return null; }
    }

    public async Task<string> PutAsync<T>(string key, T value, string? etag, CancellationToken ct)
    {
        var conditions = etag is null ? new BlobRequestConditions { IfNoneMatch = ETag.All } : new BlobRequestConditions { IfMatch = new ETag(etag) };
        var options = new BlobUploadOptions { Conditions = conditions, HttpHeaders = new BlobHttpHeaders { ContentType = "application/json" } };
        try
        {
            var result = await container.GetBlobClient(key).UploadAsync(BinaryData.FromObjectAsJson(value, json), options, ct);
            return result.Value.ETag.ToString();
        }
        catch (RequestFailedException ex) when (ex.Status is 409 or 412) { throw new StoreConflictException(key); }
    }

    public Task DeleteAsync(string key, CancellationToken ct) => container.DeleteBlobIfExistsAsync(key, cancellationToken: ct);

    public async IAsyncEnumerable<string> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var blob in container.GetBlobsAsync(BlobTraits.None, BlobStates.None, prefix, ct)) yield return blob.Name;
    }

    public Task CheckAsync(CancellationToken ct) => container.GetPropertiesAsync(cancellationToken: ct);
}
