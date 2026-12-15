using System.Diagnostics;
using Microsoft.Extensions.Primitives;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Modules.Proxy;

internal sealed record ProxyCacheSettings(ProxyCacheZone Zone, TimeSpan Valid, ComplexValue? Key,
    ComplexValue[] Bypass, ComplexValue[] NoCache, bool CacheLock, TimeSpan LockTimeout)
{
    public string Partition { get; } = Guid.NewGuid().ToString("N");
}

internal sealed record CachedResponse(byte[] Body, KeyValuePair<string, StringValues>[] Headers, long Started, TimeSpan Lifetime, long Size);

/// <summary>One LRU per configured zone, owned by the configuration generation.</summary>
internal sealed class ProxyCacheZone(long keysSize, long maxSize, TimeSpan inactive)
{
    private sealed record Entry(string Key, CachedResponse Response, long LastUsed);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _entries = [with(StringComparer.Ordinal)];
    private readonly LinkedList<Entry> _lru = new();
    private readonly long _capacity = Math.Min(maxSize, 64 * 1024 * 1024);
    private readonly long _countLimit = Math.Clamp(keysSize / 256, 1, 4096);
    private long _size;
    private long _pending;

    private readonly Dictionary<string, (SemaphoreSlim Semaphore, int Users)> _fills = [with(StringComparer.Ordinal)];
    private int _fillUsers;

    public async ValueTask<bool> TryLockAsync(string key, TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SemaphoreSlim semaphore;
        lock (_gate)
        {
            // Bound both distinct keys and requests queued behind a hot key.
            if (_fillUsers >= 4096)
            {
                return false;
            }

            if (!_fills.TryGetValue(key, out var fill))
            {
                if (_fills.Count >= _countLimit)
                {
                    return false;
                }

                fill = (new SemaphoreSlim(1, 1), 0);
            }

            semaphore = fill.Semaphore;
            _fills[key] = (semaphore, fill.Users + 1);
            _fillUsers++;
        }

        bool acquired = false;
        try
        {
            acquired = await semaphore.WaitAsync(timeout, cancellationToken);
            return acquired;
        }
        finally
        {
            if (!acquired)
            {
                DropReference(key, release: false);
            }
        }
    }

    public void Unlock(string key) => DropReference(key, release: true);

    private void DropReference(string key, bool release)
    {
        lock (_gate)
        {
            (SemaphoreSlim semaphore, int users) = _fills[key];
            if (release)
            {
                _ = semaphore.Release();
            }

            _fillUsers--;
            if (users == 1)
            {
                _ = _fills.Remove(key);
                semaphore.Dispose();
            }
            else
            {
                _fills[key] = (semaphore, users - 1);
            }
        }
    }

    public bool Reserve(long size)
    {
        lock (_gate)
        {
            if (_pending + size > _capacity)
            {
                return false;
            }

            _pending += size;
            return true;
        }
    }

    public void Release(long size)
    {
        lock (_gate)
        {
            _pending -= size;
        }
    }

    public CachedResponse? Get(string key)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out LinkedListNode<Entry>? node))
            {
                return null;
            }

            Entry item = node.Value;
            long now = Stopwatch.GetTimestamp();
            if (Stopwatch.GetElapsedTime(item.LastUsed, now) >= inactive || Stopwatch.GetElapsedTime(item.Response.Started, now) >= item.Response.Lifetime)
            {
                Remove(node);
                return null;
            }

            _lru.Remove(node);
            node.Value = item with { LastUsed = now };
            _lru.AddFirst(node);
            return item.Response;
        }
    }

    public void Store(string key, CachedResponse response)
    {
        lock (_gate)
        {
            if (response.Size > _capacity || Stopwatch.GetElapsedTime(response.Started) >= response.Lifetime)
            {
                return;
            }

            if (_entries.TryGetValue(key, out LinkedListNode<Entry>? previous))
            {
                if (previous.Value.Response.Started > response.Started)
                {
                    return;
                }

                Remove(previous);
            }

            while (_entries.Count >= _countLimit || _size + response.Size > _capacity)
            {
                Remove(_lru.Last!);
            }

            _entries.Add(key, _lru.AddFirst(new Entry(key, response, Stopwatch.GetTimestamp())));
            _size += response.Size;
        }
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        _ = _entries.Remove(node.Value.Key);
        _lru.Remove(node);
        _size -= node.Value.Response.Size;
    }
}
