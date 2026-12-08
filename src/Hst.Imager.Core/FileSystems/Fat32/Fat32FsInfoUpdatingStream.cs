using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Fat32;

/// <summary>
/// Stream for a FAT file system, which updates free cluster count and next free cluster in FAT32 file system info
/// sector, when it's disposed after being written to. DiscUtils FAT file system doesn't maintain them, so they are
/// wrong after files are written or deleted. Mount DiscUtils FAT file system with this stream and ownership dispose, so
/// stream is disposed after file system is flushed. Underlying stream isn't disposed.
/// </summary>
public class Fat32FsInfoUpdatingStream(Stream stream) : Stream
{
    private bool _disposed;

    /// <summary>
    /// Stream has been written to.
    /// </summary>
    public bool IsWritten { get; private set; }

    public override bool CanRead => stream.CanRead;
    public override bool CanSeek => stream.CanSeek;
    public override bool CanWrite => stream.CanWrite;
    public override long Length => stream.Length;

    public override long Position
    {
        get => stream.Position;
        set => stream.Position = value;
    }

    public override void Flush() => stream.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => stream.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => stream.Read(buffer, offset, count);

    public override int Read(Span<byte> buffer) => stream.Read(buffer);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        stream.ReadAsync(buffer, offset, count, cancellationToken);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        stream.ReadAsync(buffer, cancellationToken);

    public override long Seek(long offset, SeekOrigin origin) => stream.Seek(offset, origin);

    public override void SetLength(long value)
    {
        IsWritten = true;
        stream.SetLength(value);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        IsWritten = true;
        stream.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        IsWritten = true;
        stream.Write(buffer);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        IsWritten = true;
        return stream.WriteAsync(buffer, offset, count, cancellationToken);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        IsWritten = true;
        return stream.WriteAsync(buffer, cancellationToken);
    }

    public override void WriteByte(byte value)
    {
        IsWritten = true;
        stream.WriteByte(value);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;

            // FAT12 and FAT16 file systems don't have a file system info sector and are left unchanged. free
            // clusters in file system info sector are only a hint, so failing to update them must not fail dispose
            // and replace an exception thrown, while file system was used
            if (IsWritten && stream.CanWrite)
            {
                try
                {
                    // update runs on thread pool without synchronization context, so waiting for it can't deadlock,
                    // when file system is disposed on a thread with a synchronization context like a ui thread
                    Task.Run(() => Fat32Resizer.UpdateFreeClusters(stream, 0, CancellationToken.None))
                        .GetAwaiter().GetResult();
                }
                catch (Exception)
                {
                    // ignored, free clusters are counted by file system tools, when they are wrong
                }
            }
        }

        base.Dispose(disposing);
    }
}
