namespace HIDE.Installer;

/// <summary>Read-only seekable view over a slice of another stream, so ZipArchive can read an appended payload without copying it anywhere first.</summary>
internal sealed class OffsetReadStream : Stream
{
    private readonly Stream _base;
    private readonly long _start;
    private readonly long _length;
    private long _position;

    public OffsetReadStream(Stream inner, long start, long length) { _base = inner; _start = start; _length = length; }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position { get => _position; set => _position = Math.Clamp(value, 0, _length); }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_position >= _length) return 0;
        lock (_base)
        {
            _base.Position = _start + _position;
            int n = _base.Read(buffer, offset, (int)Math.Min(count, _length - _position));
            _position += n;
            return n;
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _position + offset, _ => _length + offset };
        return _position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) _base.Dispose(); base.Dispose(disposing); }
}

internal static class Payload
{
    private const string Missing = "Error: Installation payload missing.\n\nShip 'payload.zip' next to the installer or use the bundled installer executable.";

    /// <summary>
    /// Opens the install payload. Prefers a side-by-side payload.zip (dev / two-file ship); otherwise reads the zip appended to this
    /// executable (the last 8 bytes are the little-endian offset where the payload starts). The stream owns its file handle.
    /// </summary>
    public static Stream Open()
    {
        string sidecar = Path.Combine(AppContext.BaseDirectory, "payload.zip");
        if (File.Exists(sidecar)) return File.Open(sidecar, FileMode.Open, FileAccess.Read, FileShare.Read);

        string self = Environment.ProcessPath ?? throw new Exception(Missing);
        var exe = File.Open(self, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        try
        {
            if (exe.Length < 8) throw new Exception(Missing);
            byte[] footer = new byte[8];
            exe.Seek(-8, SeekOrigin.End);
            int read = 0;
            while (read < 8) { int n = exe.Read(footer, read, 8 - read); if (n == 0) break; read += n; }
            long offset = BitConverter.ToInt64(footer, 0);
            if (offset <= 0 || offset >= exe.Length - 8) throw new Exception(Missing);
            exe.Position = offset;
            if (exe.ReadByte() != 'P' || exe.ReadByte() != 'K') throw new Exception("Error: Embedded installation payload is corrupt (bad header).");
            return new OffsetReadStream(exe, offset, exe.Length - 8 - offset);
        }
        catch { exe.Dispose(); throw; }
    }
}
