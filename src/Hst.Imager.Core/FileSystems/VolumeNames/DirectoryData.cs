using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.VolumeNames;

/// <summary>
/// Root directory with 32 byte entries read from extents of equal size on disk. Only sectors with changed entries are
/// written.
/// </summary>
internal class DirectoryData
{
    public const int EntrySize = 32;

    private readonly Stream _stream;
    private readonly IReadOnlyList<long> _extentOffsets;
    private readonly int _extentSize;
    private readonly int _sectorSize;
    private readonly byte[] _data;

    private DirectoryData(Stream stream, IReadOnlyList<long> extentOffsets, int extentSize, int sectorSize)
    {
        _stream = stream;
        _extentOffsets = extentOffsets;
        _extentSize = extentSize;
        _sectorSize = sectorSize;
        _data = new byte[extentOffsets.Count * extentSize];
    }

    public int Count => _data.Length / EntrySize;

    public Span<byte> GetEntry(int index) => _data.AsSpan(index * EntrySize, EntrySize);

    public static async Task<DirectoryData> Read(Stream stream, IReadOnlyList<long> extentOffsets, int extentSize,
        int sectorSize, CancellationToken token)
    {
        var directory = new DirectoryData(stream, extentOffsets, extentSize, sectorSize);
        for (var i = 0; i < extentOffsets.Count; i++)
        {
            stream.Seek(extentOffsets[i], SeekOrigin.Begin);
            await stream.ReadExactlyAsync(directory._data.AsMemory(i * extentSize, extentSize), token);
        }

        return directory;
    }

    /// <summary>
    /// Clear entry used as end of directory for a new entry and move end of directory to next entry. Entry after end
    /// of directory isn't always zero.
    /// </summary>
    public async Task MoveEnd(int endIndex)
    {
        if (endIndex + 1 >= Count)
        {
            return;
        }

        GetEntry(endIndex + 1).Clear();
        await WriteEntry(endIndex + 1);
    }

    /// <summary>
    /// Write sector with entry.
    /// </summary>
    public async Task WriteEntry(int index)
    {
        var position = index * EntrySize / _sectorSize * _sectorSize;
        _stream.Seek(_extentOffsets[position / _extentSize] + position % _extentSize, SeekOrigin.Begin);
        await _stream.WriteAsync(_data.AsMemory(position, _sectorSize), CancellationToken.None);
    }
}
