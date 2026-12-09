using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Ntfs;

/// <summary>
/// Low level access to a NTFS volume: boot sector, MFT records and non-resident attribute data. Used for moving and
/// resizing NTFS file systems, which isn't supported by DiscUtils.
/// </summary>
public class NtfsVolume
{
    private const int ChunkSize = 1024 * 1024;

    public Stream Stream { get; }
    public long Offset { get; }
    public NtfsBootSector BootSector { get; }
    public byte[] BootSectorBytes { get; }

    /// <summary>
    /// Runs of $MFT data, which are used to read and write MFT records.
    /// </summary>
    public IReadOnlyList<NtfsRun> MftRuns { get; private set; }

    /// <summary>
    /// Runs of $MFTMirr data, which mirrors first MFT records.
    /// </summary>
    public IReadOnlyList<NtfsRun> MftMirrorRuns { get; private set; }

    public long MftRecordCount { get; private set; }
    public int MftMirrorRecordCount { get; private set; }

    public int ClusterSize => BootSector.ClusterSize;
    public long ClusterCount => BootSector.ClusterCount;
    public int RecordSize => BootSector.MftRecordSize;

    private NtfsVolume(Stream stream, long offset, NtfsBootSector bootSector, byte[] bootSectorBytes)
    {
        Stream = stream;
        Offset = offset;
        BootSector = bootSector;
        BootSectorBytes = bootSectorBytes;
    }

    public static async Task<Result<NtfsVolume>> Open(Stream stream, long offset, CancellationToken token)
    {
        var sectorResult = await NtfsBootSector.ReadSector(stream, offset, token);
        if (sectorResult.IsFaulted)
        {
            return new Result<NtfsVolume>(sectorResult.Error);
        }

        var bootSectorResult = NtfsBootSector.Parse(sectorResult.Value);
        if (bootSectorResult.IsFaulted)
        {
            return new Result<NtfsVolume>(bootSectorResult.Error);
        }

        return await Open(stream, offset, bootSectorResult.Value, sectorResult.Value, false, token);
    }

    /// <summary>
    /// Open volume using boot sector given, e.g. backup boot sector. If use mirror is true, mirrored system records
    /// ($MFT, $MFTMirr, $LogFile, $Volume), which are damaged in MFT, are read from MFT mirror.
    /// </summary>
    public static async Task<Result<NtfsVolume>> Open(Stream stream, long offset, NtfsBootSector bootSector,
        byte[] bootSectorBytes, bool useMirror, CancellationToken token)
    {
        if (offset + bootSector.Size > stream.Length)
        {
            return new Result<NtfsVolume>(new Error(
                $"NTFS file system size {bootSector.Size} bytes is larger than partition or disk"));
        }

        var volume = new NtfsVolume(stream, offset, bootSector, bootSectorBytes)
        {
            UseMirror = useMirror
        };
        var mftResult = await volume.ReadMftRuns(token);
        return mftResult.IsFaulted ? new Result<NtfsVolume>(mftResult.Error) : new Result<NtfsVolume>(volume);
    }

    /// <summary>
    /// Damaged mirrored system records are read from MFT mirror.
    /// </summary>
    public bool UseMirror { get; private init; }

    /// <summary>
    /// Number of records, which are at least mirrored in MFT mirror.
    /// </summary>
    public const int MinMirrorRecords = 4;

    /// <summary>
    /// Records, which were read from MFT mirror, as they are damaged in MFT.
    /// </summary>
    public ISet<long> RecordsReadFromMirror { get; } = new HashSet<long>();

    /// <summary>
    /// Read runs of $MFT data from MFT record 0 and its extension records listed in attribute list.
    /// </summary>
    private async Task<Result> ReadMftRuns(CancellationToken token)
    {
        // first part of mft is at mft lcn in boot sector and contains at least record 0
        var recordClusters = Math.Max(1, (RecordSize + ClusterSize - 1) / ClusterSize);
        MftRuns = [new NtfsRun(0, recordClusters, BootSector.MftLcn)];
        MftRecordCount = 1;

        var record0Result = await ReadRecord(NtfsSystemFile.Mft, token);
        if (record0Result.IsFaulted)
        {
            return new Result(record0Result.Error);
        }

        var record0 = record0Result.Value;
        var data = record0.GetAttribute(NtfsAttributeType.Data);
        if (data is not { IsNonResident: true } || data.StartVcn != 0)
        {
            return new Result(new Error("MFT record 0 doesn't have non-resident data"));
        }

        var runs = new List<NtfsRun>(data.Runs);
        MftRuns = runs.ToList();
        MftRecordCount = data.DataSize / RecordSize;

        // $mft data can continue in extension records listed in attribute list
        var attributeListResult = await ReadAttributeList(record0, token);
        if (attributeListResult.IsFaulted)
        {
            return new Result(attributeListResult.Error);
        }

        foreach (var entry in attributeListResult.Value.Where(x =>
                     x.Type == NtfsAttributeType.Data && x.Name == string.Empty && x.Record != 0)
                     .OrderBy(x => x.StartVcn))
        {
            var extensionResult = await ReadRecord(entry.Record, token);
            if (extensionResult.IsFaulted)
            {
                return new Result(extensionResult.Error);
            }

            var extensionData = extensionResult.Value.GetAttributeById(entry.AttributeId);
            if (extensionData is not { IsNonResident: true, Type: NtfsAttributeType.Data })
            {
                return new Result(new Error($"MFT extension record {entry.Record} doesn't have $MFT data"));
            }

            runs.AddRange(extensionData.Runs);
            MftRuns = runs.OrderBy(x => x.Vcn).ToList();
        }

        var lastVcn = (data.AllocatedSize + ClusterSize - 1) / ClusterSize;
        if (MftRuns.Count == 0 || MftRuns[^1].NextVcn < lastVcn)
        {
            return new Result(new Error("$MFT runs don't cover allocated size of $MFT"));
        }

        var mirrorResult = await ReadRecord(NtfsSystemFile.MftMirror, token);
        if (mirrorResult.IsFaulted)
        {
            return new Result(mirrorResult.Error);
        }

        var mirrorData = mirrorResult.Value.GetAttribute(NtfsAttributeType.Data);
        if (mirrorData is not { IsNonResident: true })
        {
            return new Result(new Error("$MFTMirr doesn't have non-resident data"));
        }

        MftMirrorRuns = mirrorData.Runs;
        MftMirrorRecordCount = (int)(mirrorData.DataSize / RecordSize);
        return new Result();
    }

    /// <summary>
    /// Use new runs of $MFT and $MFTMirr for reading and writing records, e.g. after they are relocated.
    /// </summary>
    public void SetMftRuns(IReadOnlyList<NtfsRun> mftRuns, IReadOnlyList<NtfsRun> mftMirrorRuns)
    {
        MftRuns = mftRuns;
        MftMirrorRuns = mftMirrorRuns;
    }

    public async Task<Result<NtfsFileRecord>> ReadRecord(long number, CancellationToken token)
    {
        if (number < 0 || number >= MftRecordCount)
        {
            return new Result<NtfsFileRecord>(new Error($"MFT record {number} is outside of MFT"));
        }

        var bytes = await ReadRecordBytes(number, token);
        var result = NtfsFileRecord.Parse(number, bytes);
        if (result.IsSuccess || !UseMirror || number >= Math.Max(MinMirrorRecords, MftMirrorRecordCount))
        {
            return result;
        }

        var mirrorResult = NtfsFileRecord.Parse(number, await ReadMirrorRecordBytes(number, token));
        if (mirrorResult.IsFaulted)
        {
            return result;
        }

        RecordsReadFromMirror.Add(number);
        return mirrorResult;
    }

    /// <summary>
    /// Read record bytes from MFT as stored on disk without update sequence array applied.
    /// </summary>
    public async Task<byte[]> ReadRecordBytes(long number, CancellationToken token)
    {
        var bytes = new byte[RecordSize];
        await ReadData(MftRuns, number * RecordSize, bytes, 0, bytes.Length, token);
        return bytes;
    }

    /// <summary>
    /// Read record bytes from MFT mirror as stored on disk without update sequence array applied. MFT mirror is
    /// read from mirror lcn in boot sector, until runs of $MFTMirr are read.
    /// </summary>
    public async Task<byte[]> ReadMirrorRecordBytes(long number, CancellationToken token)
    {
        var bytes = new byte[RecordSize];
        var runs = MftMirrorRuns ?? GetMirrorRunsFromBootSector();
        await ReadData(runs, number * RecordSize, bytes, 0, bytes.Length, token);
        return bytes;
    }

    /// <summary>
    /// Write record bytes as stored on disk to MFT or MFT mirror.
    /// </summary>
    public async Task WriteRecordBytes(long number, byte[] bytes, bool mirror)
    {
        await WriteData(mirror ? MftMirrorRuns ?? GetMirrorRunsFromBootSector() : MftRuns, number * RecordSize,
            bytes, 0, bytes.Length);
    }

    private IReadOnlyList<NtfsRun> GetMirrorRunsFromBootSector() =>
        [new NtfsRun(0, Math.Max(1, ((long)MinMirrorRecords * RecordSize + ClusterSize - 1) / ClusterSize),
            BootSector.MftMirrorLcn)];

    /// <summary>
    /// Enumerate bytes of all MFT records as stored on disk. Records are read in chunks, so MFT isn't kept in memory.
    /// </summary>
    public async IAsyncEnumerable<(long Number, byte[] Bytes)> EnumerateRecordBytes(IProgress<long> progress,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        var recordsPerChunk = Math.Max(1, ChunkSize / RecordSize);
        var buffer = new byte[recordsPerChunk * RecordSize];
        for (long first = 0; first < MftRecordCount; first += recordsPerChunk)
        {
            token.ThrowIfCancellationRequested();
            var count = (int)Math.Min(recordsPerChunk, MftRecordCount - first);
            await ReadData(MftRuns, first * RecordSize, buffer, 0, count * RecordSize, token);
            for (var i = 0; i < count; i++)
            {
                yield return (first + i, buffer.AsSpan(i * RecordSize, RecordSize).ToArray());
            }

            progress?.Report((first + count) * RecordSize);
        }
    }

    /// <summary>
    /// Write record to MFT and to MFT mirror, if record is mirrored.
    /// </summary>
    public async Task WriteRecord(NtfsFileRecord record)
    {
        var bytes = NtfsFixup.Prepare(record.Bytes);
        await WriteData(MftRuns, record.Number * RecordSize, bytes, 0, bytes.Length);
        if (record.Number < MftMirrorRecordCount)
        {
            await WriteData(MftMirrorRuns, record.Number * RecordSize, bytes, 0, bytes.Length);
        }
    }

    /// <summary>
    /// Enumerate MFT records in use. Records are read in chunks, so MFT isn't kept in memory.
    /// </summary>
    public async IAsyncEnumerable<Result<NtfsFileRecord>> EnumerateRecords(IProgress<long> progress,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        var recordsPerChunk = Math.Max(1, ChunkSize / RecordSize);
        var buffer = new byte[recordsPerChunk * RecordSize];
        for (long first = 0; first < MftRecordCount; first += recordsPerChunk)
        {
            token.ThrowIfCancellationRequested();
            var count = (int)Math.Min(recordsPerChunk, MftRecordCount - first);
            await ReadData(MftRuns, first * RecordSize, buffer, 0, count * RecordSize, token);
            for (var i = 0; i < count; i++)
            {
                var bytes = buffer.AsSpan(i * RecordSize, RecordSize).ToArray();
                if (!NtfsFileRecord.HasFileSignature(bytes) ||
                    (BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(0x16)) & NtfsFileRecord.FlagInUse) == 0)
                {
                    continue;
                }

                yield return NtfsFileRecord.Parse(first + i, bytes);
            }

            progress?.Report((first + count) * RecordSize);
        }
    }

    public record AttributeListEntry(uint Type, string Name, long StartVcn, long Record, ushort AttributeId);

    /// <summary>
    /// Read attribute list of record. Returns empty list, if record doesn't have an attribute list.
    /// </summary>
    public async Task<Result<List<AttributeListEntry>>> ReadAttributeList(NtfsFileRecord record,
        CancellationToken token)
    {
        var entries = new List<AttributeListEntry>();
        var attribute = record.GetAttribute(NtfsAttributeType.AttributeList);
        if (attribute == null)
        {
            return new Result<List<AttributeListEntry>>(entries);
        }

        byte[] bytes;
        if (attribute.IsNonResident)
        {
            bytes = new byte[attribute.DataSize];
            await ReadData(attribute.Runs, 0, bytes, 0, bytes.Length, token);
        }
        else
        {
            bytes = record.GetResidentValue(attribute).ToArray();
        }

        var position = 0;
        while (position + 0x1a <= bytes.Length)
        {
            var span = bytes.AsSpan(position);
            var type = BinaryPrimitives.ReadUInt32LittleEndian(span);
            var length = BinaryPrimitives.ReadUInt16LittleEndian(span[0x04..]);
            if (length < 0x1a || position + length > bytes.Length)
            {
                return new Result<List<AttributeListEntry>>(
                    new Error($"MFT record {record.Number} has invalid attribute list"));
            }

            var nameLength = span[0x06];
            var nameOffset = span[0x07];
            var name = nameLength == 0
                ? string.Empty
                : System.Text.Encoding.Unicode.GetString(bytes, position + nameOffset, nameLength * 2);
            entries.Add(new AttributeListEntry(type, name,
                BinaryPrimitives.ReadInt64LittleEndian(span[0x08..]),
                (long)(BinaryPrimitives.ReadUInt64LittleEndian(span[0x10..]) & 0xffffffffffff),
                BinaryPrimitives.ReadUInt16LittleEndian(span[0x18..])));
            position += length;
        }

        return new Result<List<AttributeListEntry>>(entries);
    }

    public long GetClusterOffset(long lcn) => Offset + lcn * ClusterSize;

    /// <summary>
    /// Read data of non-resident attribute at byte offset. Sparse runs and data outside of runs are read as zeros.
    /// </summary>
    public async Task ReadData(IReadOnlyList<NtfsRun> runs, long position, byte[] buffer, int offset, int count,
        CancellationToken token)
    {
        while (count > 0)
        {
            var (run, runOffset, length) = MapPosition(runs, position, count);
            if (run?.Lcn == null)
            {
                Array.Clear(buffer, offset, length);
            }
            else
            {
                Stream.Seek(GetClusterOffset(run.Value.Lcn.Value) + runOffset, SeekOrigin.Begin);
                await Stream.ReadExactlyAsync(buffer.AsMemory(offset, length), token);
            }

            position += length;
            offset += length;
            count -= length;
        }
    }

    /// <summary>
    /// Write data of non-resident attribute at byte offset. Data in sparse runs isn't written.
    /// </summary>
    public async Task WriteData(IReadOnlyList<NtfsRun> runs, long position, byte[] buffer, int offset, int count)
    {
        while (count > 0)
        {
            var (run, runOffset, length) = MapPosition(runs, position, count);
            if (run?.Lcn == null)
            {
                throw new IOException($"Can't write data at position {position} outside of allocated runs");
            }

            Stream.Seek(GetClusterOffset(run.Value.Lcn.Value) + runOffset, SeekOrigin.Begin);
            await Stream.WriteAsync(buffer.AsMemory(offset, length), CancellationToken.None);

            position += length;
            offset += length;
            count -= length;
        }
    }

    /// <summary>
    /// Find run containing byte position and return offset in run and number of bytes, which can be read from run.
    /// </summary>
    private (NtfsRun? Run, long RunOffset, int Length) MapPosition(IReadOnlyList<NtfsRun> runs, long position,
        int count)
    {
        var vcn = position / ClusterSize;

        // binary search for run containing vcn
        int low = 0, high = runs.Count - 1;
        while (low <= high)
        {
            var middle = low + (high - low) / 2;
            var run = runs[middle];
            if (vcn < run.Vcn)
            {
                high = middle - 1;
            }
            else if (vcn >= run.NextVcn)
            {
                low = middle + 1;
            }
            else
            {
                var runOffset = position - run.Vcn * ClusterSize;
                var available = run.Length * ClusterSize - runOffset;
                return (run, runOffset, (int)Math.Min(count, available));
            }
        }

        // position isn't in a run, so data up to next run is read as zeros
        var next = low < runs.Count ? runs[low].Vcn * ClusterSize - position : count;
        return (null, 0, (int)Math.Min(count, Math.Max(1, next)));
    }

    /// <summary>
    /// Read cluster bitmap from $Bitmap data.
    /// </summary>
    public async Task<Result<(NtfsFileRecord Record, NtfsClusterBitmap Bitmap)>> ReadBitmap(CancellationToken token)
    {
        var recordResult = await ReadRecord(NtfsSystemFile.Bitmap, token);
        if (recordResult.IsFaulted)
        {
            return new Result<(NtfsFileRecord, NtfsClusterBitmap)>(recordResult.Error);
        }

        var record = recordResult.Value;
        var data = record.GetAttribute(NtfsAttributeType.Data);
        if (data is not { IsNonResident: true } || data.StartVcn != 0 ||
            record.GetAttribute(NtfsAttributeType.AttributeList) != null)
        {
            return new Result<(NtfsFileRecord, NtfsClusterBitmap)>(
                new Error("$Bitmap has unsupported layout, only non-resident data in one record is supported"));
        }

        if (data.DataSize * 8 < ClusterCount)
        {
            return new Result<(NtfsFileRecord, NtfsClusterBitmap)>(
                new Error($"$Bitmap size {data.DataSize} is too small for {ClusterCount} clusters"));
        }

        var bytes = new byte[data.DataSize];
        await ReadData(data.Runs, 0, bytes, 0, bytes.Length, token);
        return new Result<(NtfsFileRecord, NtfsClusterBitmap)>((record, new NtfsClusterBitmap(bytes)));
    }

    /// <summary>
    /// Copy clusters from source lcn to destination lcn. Source and destination must not overlap.
    /// </summary>
    public async Task CopyClusters(long sourceLcn, long destinationLcn, long count, byte[] buffer)
    {
        var clustersPerChunk = buffer.Length / ClusterSize;
        while (count > 0)
        {
            var clusters = (int)Math.Min(clustersPerChunk, count);
            var length = clusters * ClusterSize;
            Stream.Seek(GetClusterOffset(sourceLcn), SeekOrigin.Begin);
            await Stream.ReadExactlyAsync(buffer.AsMemory(0, length), CancellationToken.None);
            Stream.Seek(GetClusterOffset(destinationLcn), SeekOrigin.Begin);
            await Stream.WriteAsync(buffer.AsMemory(0, length), CancellationToken.None);
            sourceLcn += clusters;
            destinationLcn += clusters;
            count -= clusters;
        }
    }
}
