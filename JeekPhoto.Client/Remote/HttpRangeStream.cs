using System.Net.Http.Headers;

namespace JeekPhoto.Client.Remote;

/// <summary>
/// A read-only, seekable stream over an HTTP resource that supports Range requests, fetched in
/// chunks as it is read. LibVLC reads the server's videos through it, so they go through the
/// pinned connection like everything else and seeking only downloads what is watched.
/// </summary>
public sealed class HttpRangeStream(ServerConnection connection, string pathAndQuery, long length) : Stream
{
    private const int ChunkSize = 1 << 20;

    private byte[] _chunk = [];
    private long _chunkStart = -1;
    private long _position;

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => length;

    public override long Position
    {
        get => _position;
        set => _position = Math.Clamp(value, 0, length);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_position >= length || buffer.Length == 0)
            return 0;
        if (_chunkStart < 0 || _position < _chunkStart || _position >= _chunkStart + _chunk.Length)
            Fetch(_position);
        var offset = (int)(_position - _chunkStart);
        var count = Math.Min(buffer.Length, _chunk.Length - offset);
        _chunk.AsSpan(offset, count).CopyTo(buffer);
        _position += count;
        return count;
    }

    /// <summary>LibVLC calls from its own threads, without a synchronization context: waiting here is safe.</summary>
    private void Fetch(long start)
    {
        var end = Math.Min(length, start + ChunkSize) - 1;
        using var response = connection.SendAsync(host =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, host + pathAndQuery);
            request.Headers.Range = new RangeHeaderValue(start, end);
            return request;
        }).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        _chunk = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        _chunkStart = start;
        if (_chunk.Length == 0)
            throw new IOException("The server sent no data.");
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => length + offset,
        };
        return _position;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
