namespace NginxSharp.Server.Modules.Grpc;

/// <summary>
/// A request body that can be sent again. Everything read from the client is kept up to <paramref name="limit"/> bytes,
/// so a new attempt replays it and then continues with the rest. Past the limit the body is passed through and
/// <see cref="Replayable"/> turns false. Reads of the client body are serialized, because an abandoned attempt may
/// still be waiting for client data when the next one starts.
/// </summary>
internal sealed class ReplayableBody(Stream source, int limit)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _lock = new();
    private byte[] _recorded = new byte[Math.Min(limit, 16 * 1024)];
    private int _length;
    private bool _eof;

    public bool Replayable { get; private set; } = true;

    /// <summary>A stream for one attempt, starting from the first byte.</summary>
    public Stream Open() => new Reader(this);

    private async ValueTask<int> ReadAsync(Reader reader, Memory<byte> buffer, CancellationToken token)
    {
        while (true)
        {
            lock (_lock)
            {
                if (reader.Offset < _length)
                {
                    int count = Math.Min(buffer.Length, _length - reader.Offset);
                    _recorded.AsMemory(reader.Offset, count).CopyTo(buffer);
                    reader.Offset += count;
                    return count;
                }

                if (_eof)
                {
                    return 0;
                }
            }

            await _gate.WaitAsync(token);
            try
            {
                lock (_lock)
                {
                    if (reader.Offset < _length || _eof)
                    {
                        continue;
                    }
                }

                if (!Replayable)
                {
                    // Only the attempt that read past the limit can still be running.
                    int direct = await source.ReadAsync(buffer, token);
                    reader.Offset += direct;
                    return direct;
                }

                byte[] chunk = new byte[16 * 1024];
                int read = await source.ReadAsync(chunk, token);
                lock (_lock)
                {
                    if (read == 0)
                    {
                        _eof = true;
                        continue;
                    }

                    if (_length + read > _recorded.Length)
                    {
                        Array.Resize(ref _recorded, Math.Max(_recorded.Length * 2, _length + read));
                    }

                    chunk.AsSpan(0, read).CopyTo(_recorded.AsSpan(_length));
                    _length += read;
                    if (_length > limit)
                    {
                        // This attempt still gets every byte; another one could not.
                        Replayable = false;
                    }
                }
            }
            finally
            {
                _ = _gate.Release();
            }
        }
    }

    private sealed class Reader(ReplayableBody owner) : Stream
    {
        public int Offset;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => Offset; set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => owner.ReadAsync(this, buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
