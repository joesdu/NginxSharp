using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Primitives;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Modules.Proxy;

/// <summary><c>proxy_cache_use_stale</c> conditions.</summary>
[Flags]
internal enum StaleConditions
{
    None = 0,
    Error = 1,
    Timeout = 2,
    InvalidHeader = 4,
    Updating = 8,
    Http500 = 16,
    Http502 = 32,
    Http503 = 64,
    Http504 = 128,
    Http403 = 256,
    Http404 = 512,
    Http429 = 1024,
}

/// <param name="Partition">A hash of the cache policy: a policy change makes earlier entries unreachable.</param>
internal sealed record ProxyCacheSettings(ProxyCacheZone Zone, TimeSpan Valid, ComplexValue? Key,
    ComplexValue[] Bypass, ComplexValue[] NoCache, bool CacheLock, TimeSpan LockTimeout, string Partition)
{
    public StaleConditions UseStale { get; init; }

    public bool Revalidate { get; init; }

    public bool BackgroundUpdate { get; init; }
}

/// <summary>A cached response. Memory zones keep <see cref="Body"/>; disk zones keep the body in <see cref="File"/>.</summary>
internal sealed record CachedResponse(KeyValuePair<string, StringValues>[] Headers, DateTime Created, TimeSpan Lifetime, long Size)
{
    public byte[]? Body { get; init; }

    public string? File { get; init; }

    public long BodyOffset { get; init; }

    public long BodyLength { get; init; }

    /// <summary>From <c>Cache-Control: stale-while-revalidate</c>.</summary>
    public TimeSpan StaleWhileRevalidate { get; init; }

    /// <summary>From <c>Cache-Control: stale-if-error</c>.</summary>
    public TimeSpan StaleIfError { get; init; }

    /// <summary><c>must-revalidate</c> or <c>proxy-revalidate</c>: never served stale.</summary>
    public bool MustRevalidate { get; init; }

    public bool IsFresh(DateTime now) => now - Created < Lifetime;

    public bool StaleWithin(DateTime now, TimeSpan window) => !MustRevalidate && now - Created < Lifetime + window;

    public string? Header(string name) => Headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value.ToString() is { Length: > 0 } v ? v : null;
}

/// <summary>
/// One LRU per <c>proxy_cache_path</c> zone. With a path, bodies are stored on disk (written to a temporary file and
/// renamed into place) and an index is rebuilt from the files after a restart; the zone's state survives reloads when its
/// definition is unchanged. Expired entries are kept until they are inactive or evicted so they can be served stale or
/// revalidated.
/// </summary>
internal sealed class ProxyCacheZone
{
    private const int MemoryEntryLimit = 1024 * 1024;
    private static readonly byte[] Magic = "NXSCACHE"u8.ToArray();
    private const int FormatVersion = 1;

    private sealed record Definition(long KeysSize, long MaxSize, TimeSpan Inactive, string? Path, int[] Levels)
    {
        public bool Equals(Definition? other) => other is not null && KeysSize == other.KeysSize && MaxSize == other.MaxSize &&
            Inactive == other.Inactive && Path == other.Path && Levels.SequenceEqual(other.Levels);

        public override int GetHashCode() => HashCode.Combine(KeysSize, MaxSize, Inactive, Path);
    }

    private sealed record Entry(string Key, CachedResponse Response, DateTime LastUsed);

    private sealed class State
    {
        public readonly Lock Gate = new();
        public readonly Dictionary<string, LinkedListNode<Entry>> Entries = [with(StringComparer.Ordinal)];
        public readonly LinkedList<Entry> Lru = new();
        public readonly Dictionary<string, (SemaphoreSlim Semaphore, int Users)> Fills = [with(StringComparer.Ordinal)];
        public long Size;
        public long Pending;
        public int FillUsers;
        public Task? Loader;

        /// <summary>Temporary files older than this were left by an earlier process; newer ones belong to live captures.</summary>
        public readonly DateTime CreatedAt = DateTime.UtcNow;
    }

    private readonly Definition _definition;
    private readonly long _capacity;
    private readonly long _countLimit;
    private State _state = new();

    public ProxyCacheZone(long keysSize, long maxSize, TimeSpan inactive, string? path = null, int[]? levels = null)
    {
        _definition = new Definition(keysSize, maxSize, inactive, path, levels ?? []);
        _capacity = path is null ? Math.Min(maxSize, 64 * 1024 * 1024) : maxSize;
        _countLimit = path is null ? Math.Clamp(keysSize / 256, 1, 4096) : Math.Clamp(keysSize / 128, 1, 1 << 20);
    }

    public string? Path => _definition.Path;

    /// <summary>The largest body one entry may hold.</summary>
    public long MaxEntrySize => Path is null ? MemoryEntryLimit : Math.Min(_capacity, 1L << 30);

    /// <summary>Adopts the previous generation's entries when the zone definition is unchanged.</summary>
    public void Inherit(ProxyCacheZone previous)
    {
        if (_definition.Equals(previous._definition))
        {
            _state = previous._state;
        }
    }

    public async ValueTask<bool> TryLockAsync(string key, TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        State state = _state;
        SemaphoreSlim semaphore;
        lock (state.Gate)
        {
            // Bound both distinct keys and requests queued behind a hot key.
            if (state.FillUsers >= 4096)
            {
                return false;
            }

            if (!state.Fills.TryGetValue(key, out var fill))
            {
                if (state.Fills.Count >= Math.Min(_countLimit, 4096))
                {
                    return false;
                }

                fill = (new SemaphoreSlim(1, 1), 0);
            }

            semaphore = fill.Semaphore;
            state.Fills[key] = (semaphore, fill.Users + 1);
            state.FillUsers++;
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
                DropReference(state, key, release: false);
            }
        }
    }

    public void Unlock(string key) => DropReference(_state, key, release: true);

    private static void DropReference(State state, string key, bool release)
    {
        lock (state.Gate)
        {
            (SemaphoreSlim semaphore, int users) = state.Fills[key];
            if (release)
            {
                _ = semaphore.Release();
            }

            state.FillUsers--;
            if (users == 1)
            {
                _ = state.Fills.Remove(key);
                semaphore.Dispose();
            }
            else
            {
                state.Fills[key] = (semaphore, users - 1);
            }
        }
    }

    public bool Reserve(long size)
    {
        State state = _state;
        lock (state.Gate)
        {
            if (state.Pending + size > _capacity)
            {
                return false;
            }

            state.Pending += size;
            return true;
        }
    }

    public void Release(long size)
    {
        State state = _state;
        lock (state.Gate)
        {
            state.Pending -= size;
        }
    }

    /// <summary>Returns a fresh entry, or <see langword="null"/>.</summary>
    public CachedResponse? Get(string key) => Lookup(key) is { } entry && entry.IsFresh(DateTime.UtcNow) ? entry : null;

    /// <summary>Returns the entry for <paramref name="key"/>, fresh or stale, unless it became inactive.</summary>
    public CachedResponse? Lookup(string key)
    {
        State state = EnsureLoaded();
        List<string> unused = [];
        try
        {
            lock (state.Gate)
            {
                DateTime now = DateTime.UtcNow;
                Purge(state, now, unused);
                if (!state.Entries.TryGetValue(key, out LinkedListNode<Entry>? node))
                {
                    return null;
                }

                state.Lru.Remove(node);
                node.Value = node.Value with { LastUsed = now };
                state.Lru.AddFirst(node);
                return node.Value.Response;
            }
        }
        finally
        {
            DeleteFiles(unused);
        }
    }

    /// <summary>Drops an entry whose file disappeared or became unreadable.</summary>
    public void Remove(string key, CachedResponse response)
    {
        State state = _state;
        List<string> unused = [];
        lock (state.Gate)
        {
            if (state.Entries.TryGetValue(key, out LinkedListNode<Entry>? node) && ReferenceEquals(node.Value.Response, response))
            {
                Remove(state, node, unused);
            }
        }

        DeleteFiles(unused);
    }

    /// <summary>
    /// Publishes <paramref name="response"/>. For a disk zone its <see cref="CachedResponse.File"/> is a complete temporary
    /// file from <see cref="CreateTempFile"/>, which is moved into the cache directory.
    /// </summary>
    public void Store(string key, CachedResponse response)
    {
        State state = EnsureLoaded();
        List<string> unused = [];
        if (Path is not null && response.File is { } temp)
        {
            string target = FilePath(key);
            try
            {
                _ = Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
                File.Move(temp, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DeleteFiles([temp]);
                return;
            }

            response = response with { File = target };
        }

        lock (state.Gate)
        {
            DateTime now = DateTime.UtcNow;
            if (response.Size > _capacity || now - response.Created >= response.Lifetime)
            {
                AddFile(unused, response);
            }
            else if (state.Entries.TryGetValue(key, out LinkedListNode<Entry>? previous) && previous.Value.Response.Created > response.Created)
            {
                AddFile(unused, response);
            }
            else
            {
                if (previous is not null)
                {
                    // The loader may have indexed the file this store just moved into place.
                    Remove(state, previous, previous.Value.Response.File == response.File ? [] : unused);
                }

                Purge(state, now, unused);
                while (state.Lru.Last is { } last && (state.Entries.Count >= _countLimit || state.Size + response.Size > _capacity))
                {
                    Remove(state, last, unused);
                }

                state.Entries.Add(key, state.Lru.AddFirst(new Entry(key, response, now)));
                state.Size += response.Size;
            }
        }

        DeleteFiles(unused);
    }

    private static void AddFile(List<string> unused, CachedResponse response)
    {
        if (response.File is { } file)
        {
            unused.Add(file);
        }
    }

    private void Purge(State state, DateTime now, List<string> unused)
    {
        while (state.Lru.Last is { } last && now - last.Value.LastUsed >= _definition.Inactive)
        {
            Remove(state, last, unused);
        }
    }

    private static void Remove(State state, LinkedListNode<Entry> node, List<string> unused)
    {
        _ = state.Entries.Remove(node.Value.Key);
        state.Lru.Remove(node);
        state.Size -= node.Value.Response.Size;
        AddFile(unused, node.Value.Response);
    }

    private static void DeleteFiles(List<string> files)
    {
        foreach (string file in files)
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file that cannot be removed now is found again and dropped by the next loader run.
            }
        }
    }

    // ---- disk format -------------------------------------------------------------------------------------------------

    /// <summary>Creates a temporary file in the zone (same volume, so publishing is an atomic rename).</summary>
    public FileStream CreateTempFile()
    {
        string dir = System.IO.Path.Combine(Path!, "temp");
        _ = Directory.CreateDirectory(dir);
        return new FileStream(System.IO.Path.Combine(dir, Guid.NewGuid().ToString("N")), FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous);
    }

    private string FilePath(string key)
    {
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        string dir = Path!;
        int end = hash.Length;
        foreach (int level in _definition.Levels)
        {
            dir = System.IO.Path.Combine(dir, hash.Substring(end - level, level));
            end -= level;
        }

        // A unique suffix keeps a slower, older response from overwriting the file of a newer entry.
        return System.IO.Path.Combine(dir, $"{hash}.{Guid.NewGuid():N}");
    }

    /// <summary>Writes the entry header; the body follows at <see cref="CachedResponse.BodyOffset"/>.</summary>
    public static byte[] EncodeHeader(string key, CachedResponse response)
    {
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(FormatVersion);
            writer.Write(key);
            writer.Write(response.Created.Ticks);
            writer.Write(response.Lifetime.Ticks);
            writer.Write(response.StaleWhileRevalidate.Ticks);
            writer.Write(response.StaleIfError.Ticks);
            writer.Write(response.MustRevalidate);
            writer.Write(response.Headers.Length);
            foreach ((string name, StringValues values) in response.Headers)
            {
                writer.Write(name);
                writer.Write(values.Count);
                foreach (string? value in values)
                {
                    writer.Write(value ?? "");
                }
            }

            writer.Write(response.BodyLength);
        }

        return buffer.ToArray();
    }

    private static (string Key, CachedResponse Response)? Decode(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new BinaryReader(stream, Encoding.UTF8);
            if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic) || reader.ReadInt32() != FormatVersion)
            {
                return null;
            }

            string key = reader.ReadString();
            var created = new DateTime(reader.ReadInt64(), DateTimeKind.Utc);
            var lifetime = new TimeSpan(reader.ReadInt64());
            var swr = new TimeSpan(reader.ReadInt64());
            var sie = new TimeSpan(reader.ReadInt64());
            bool mustRevalidate = reader.ReadBoolean();
            int count = reader.ReadInt32();
            if (count is < 0 or > 1024)
            {
                return null;
            }

            var headers = new KeyValuePair<string, StringValues>[count];
            for (int i = 0; i < count; i++)
            {
                string name = reader.ReadString();
                int values = reader.ReadInt32();
                if (values is < 0 or > 1024)
                {
                    return null;
                }

                string[] list = new string[values];
                for (int j = 0; j < values; j++)
                {
                    list[j] = reader.ReadString();
                }

                headers[i] = new(name, list);
            }

            long length = reader.ReadInt64();
            long offset = stream.Position;
            if (length < 0 || offset + length != stream.Length)
            {
                return null;
            }

            return (key, new CachedResponse(headers, created, lifetime, EntrySize(stream.Length, headers))
            {
                File = file,
                BodyOffset = offset,
                BodyLength = length,
                StaleWhileRevalidate = swr,
                StaleIfError = sie,
                MustRevalidate = mustRevalidate,
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The bytes an entry accounts for against the zone size.</summary>
    public static long EntrySize(long body, IEnumerable<KeyValuePair<string, StringValues>> headers) =>
        body + 512L + headers.Sum(h => 64L + 2L * (h.Key.Length + h.Value.ToString().Length));

    private State EnsureLoaded()
    {
        State state = _state;
        if (Path is not null && state.Loader is null)
        {
            lock (state.Gate)
            {
                state.Loader ??= Task.Run(() => Load(state));
            }
        }

        return state;
    }

    /// <summary>Rebuilds the index from the cache directory, like nginx's cache loader.</summary>
    private void Load(State state)
    {
        if (!Directory.Exists(Path))
        {
            return;
        }

        string temp = System.IO.Path.Combine(Path!, "temp");
        List<string> unused = [];
        try
        {
            foreach (string file in Directory.EnumerateFiles(Path!, "*", SearchOption.AllDirectories))
            {
                if (file.StartsWith(temp + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    // Left over by an interrupted write of an earlier process.
                    if (File.GetLastWriteTimeUtc(file) < state.CreatedAt)
                    {
                        unused.Add(file);
                    }

                    continue;
                }

                if (Decode(file) is not ({ } key, { } response))
                {
                    unused.Add(file);
                    continue;
                }

                lock (state.Gate)
                {
                    if (state.Entries.TryGetValue(key, out LinkedListNode<Entry>? existing))
                    {
                        if (existing.Value.Response.File == file)
                        {
                            continue;
                        }

                        if (existing.Value.Response.Created >= response.Created)
                        {
                            unused.Add(file);
                            continue;
                        }

                        Remove(state, existing, unused);
                    }

                    if (state.Entries.Count >= _countLimit || state.Size + response.Size > _capacity)
                    {
                        unused.Add(file);
                        continue;
                    }

                    // Loaded entries are least recently used; live traffic stays ahead of them.
                    state.Entries.Add(key, state.Lru.AddLast(new Entry(key, response, DateTime.UtcNow)));
                    state.Size += response.Size;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unreadable directory leaves the remaining files unindexed; they are not served.
        }

        DeleteFiles(unused);
    }

    /// <summary>Waits until the startup index scan finished (tests and diagnostics).</summary>
    internal Task WaitLoadedAsync() => EnsureLoaded().Loader ?? Task.CompletedTask;
}
