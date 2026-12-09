using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Ntfs.Doctor;

/// <summary>
/// NTFS volume opened for checking, repairing and salvaging. Backup boot sector is used, if boot sector is damaged,
/// and mirrored system records are read from MFT mirror, if they are damaged in MFT.
/// </summary>
public class NtfsDoctorVolume
{
    /// <summary>
    /// Max size of attribute data read into memory, e.g. directory indexes.
    /// </summary>
    public const long MaxAttributeDataSize = 256L * 1024 * 1024;

    public NtfsVolume Volume { get; private init; }

    /// <summary>
    /// Boot sector used, which is boot sector or backup boot sector, if boot sector is invalid.
    /// </summary>
    public NtfsBootSector BootSector => Volume.BootSector;

    /// <summary>
    /// Boot sector at start of file system is valid.
    /// </summary>
    public bool BootSectorValid { get; private init; }

    /// <summary>
    /// Offset of backup boot sector relative to start of file system.
    /// </summary>
    public long BackupBootSectorOffset { get; private init; }

    /// <summary>
    /// Backup boot sector is valid.
    /// </summary>
    public bool BackupBootSectorValid { get; private init; }

    /// <summary>
    /// Bytes of boot sector and backup boot sector as read from disk, sector size bytes each.
    /// </summary>
    public byte[] BootSectorBytes { get; private init; }

    public byte[] BackupBootSectorBytes { get; private init; }

    public int ClusterSize => Volume.ClusterSize;
    public long ClusterCount => Volume.ClusterCount;

    /// <summary>
    /// File system at offset has a valid boot sector or backup boot sector. Size of partition is used to find backup
    /// boot sector in last sector of partition, if boot sector is invalid.
    /// </summary>
    public static async Task<bool> HasFileSystem(Stream stream, long offset, long? size,
        CancellationToken token = default)
    {
        try
        {
            return (await FindBootSector(stream, offset, size, token)).BootSector != null;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Open NTFS file system at offset. Size of partition is used to find backup boot sector in last sector of
    /// partition, if boot sector is invalid.
    /// </summary>
    public static async Task<Result<NtfsDoctorVolume>> Open(Stream stream, long offset, long? size,
        CancellationToken token)
    {
        var (bootSector, bootSectorValid, backupOffset) = await FindBootSector(stream, offset, size, token);
        if (bootSector == null)
        {
            return new Result<NtfsDoctorVolume>(new Error(
                "Boot sector and backup boot sector don't contain a valid NTFS file system"));
        }

        var bytesPerSector = bootSector.BytesPerSector;
        var bootSectorBytes = await ReadSector(stream, offset, bytesPerSector, token);
        var backupBytes = await ReadSector(stream, offset + backupOffset, bytesPerSector, token);
        var backupValid = backupBytes != null && NtfsBootSector.Parse(backupBytes).IsSuccess;

        var volumeResult = await NtfsVolume.Open(stream, offset, bootSector,
            bootSectorValid ? bootSectorBytes : backupBytes, true, token);
        if (volumeResult.IsFaulted)
        {
            return new Result<NtfsDoctorVolume>(volumeResult.Error);
        }

        return new Result<NtfsDoctorVolume>(new NtfsDoctorVolume
        {
            Volume = volumeResult.Value,
            BootSectorValid = bootSectorValid,
            BackupBootSectorOffset = backupOffset,
            BackupBootSectorValid = backupValid,
            BootSectorBytes = bootSectorBytes,
            BackupBootSectorBytes = backupBytes
        });
    }

    /// <summary>
    /// Find valid boot sector. Boot sector at start of file system is used, if valid. Otherwise backup boot sector
    /// in last sector of partition is used.
    /// </summary>
    private static async Task<(NtfsBootSector BootSector, bool Valid, long BackupOffset)> FindBootSector(
        Stream stream, long offset, long? size, CancellationToken token)
    {
        var sector = await ReadSector(stream, offset, 512, token);
        var bootSectorResult = sector == null ? null : NtfsBootSector.Parse(sector);
        if (bootSectorResult is { IsSuccess: true })
        {
            return (bootSectorResult.Value, true, bootSectorResult.Value.BackupBootSectorOffset);
        }

        if (size is not > 0)
        {
            return (null, false, 0);
        }

        // backup boot sector is in last sector of partition, which is checked for 512 and 4096 bytes per sector
        foreach (var sectorSize in new[] { 512, 4096 })
        {
            var backupOffset = size.Value - sectorSize;
            var backup = await ReadSector(stream, offset + backupOffset, 512, token);
            var backupResult = backup == null ? null : NtfsBootSector.Parse(backup);
            if (backupResult is { IsSuccess: true } && backupResult.Value.BytesPerSector == sectorSize)
            {
                return (backupResult.Value, false, backupOffset);
            }
        }

        return (null, false, 0);
    }

    private static async Task<byte[]> ReadSector(Stream stream, long offset, int size, CancellationToken token)
    {
        if (offset < 0 || offset + size > stream.Length)
        {
            return null;
        }

        var bytes = new byte[size];
        stream.Seek(offset, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(bytes, token);
        return bytes;
    }

    /// <summary>
    /// Write sector bytes at offset relative to start of file system.
    /// </summary>
    public async Task WriteSector(long offset, byte[] bytes)
    {
        Volume.Stream.Seek(Volume.Offset + offset, SeekOrigin.Begin);
        await Volume.Stream.WriteAsync(bytes, CancellationToken.None);
    }

    /// <summary>
    /// Read file with base record and attributes from extension records listed in attribute list.
    /// </summary>
    public async Task<Result<NtfsFile>> ReadFile(long number, CancellationToken token)
    {
        var recordResult = await Volume.ReadRecord(number, token);
        if (recordResult.IsFaulted)
        {
            return new Result<NtfsFile>(recordResult.Error);
        }

        return await ReadFile(recordResult.Value, token);
    }

    /// <summary>
    /// Read file with base record and attributes from extension records listed in attribute list.
    /// </summary>
    public async Task<Result<NtfsFile>> ReadFile(NtfsFileRecord record, CancellationToken token)
    {
        var file = new NtfsFile(record);
        if (record.GetAttribute(NtfsAttributeType.AttributeList) == null)
        {
            return new Result<NtfsFile>(file);
        }

        Result<List<NtfsVolume.AttributeListEntry>> entriesResult;
        try
        {
            entriesResult = await Volume.ReadAttributeList(record, token);
        }
        catch (IOException e)
        {
            return new Result<NtfsFile>(new Error($"MFT record {record.Number} attribute list can't be read: {e.Message}"));
        }

        if (entriesResult.IsFaulted)
        {
            return new Result<NtfsFile>(entriesResult.Error);
        }

        foreach (var extensionNumber in entriesResult.Value.Select(x => x.Record).Where(x => x != record.Number)
                     .Distinct())
        {
            var extensionResult = await Volume.ReadRecord(extensionNumber, token);
            if (extensionResult.IsFaulted)
            {
                return new Result<NtfsFile>(extensionResult.Error);
            }

            if (extensionResult.Value.BaseRecord != record.Number)
            {
                return new Result<NtfsFile>(new Error(
                    $"MFT record {extensionNumber} listed in attribute list of MFT record {record.Number} isn't an extension record of it"));
            }

            file.AddExtension(extensionResult.Value);
        }

        return new Result<NtfsFile>(file);
    }

    /// <summary>
    /// Read data of attribute with type and name. Data of non-resident attributes split over several records are
    /// combined. Compressed and encrypted attributes are not supported. Returns null, if attribute doesn't exist.
    /// </summary>
    public async Task<Result<byte[]>> ReadAttributeData(NtfsFile file, uint type, string name,
        CancellationToken token)
    {
        var segments = file.GetAttributes(type, name).ToList();
        if (segments.Count == 0)
        {
            return new Result<byte[]>((byte[])null);
        }

        var (record, first) = segments[0];
        if (!first.IsNonResident)
        {
            return new Result<byte[]>(record.GetResidentValue(first).ToArray());
        }

        if (first.IsCompressed || (first.Flags & NtfsAttribute.FlagEncrypted) != 0)
        {
            return new Result<byte[]>(new Error(
                $"MFT record {file.Number} attribute type 0x{type:x} is compressed or encrypted"));
        }

        var dataAttribute = segments.Select(x => x.Attribute).FirstOrDefault(x => x.StartVcn == 0);
        if (dataAttribute == null || dataAttribute.DataSize < 0 || dataAttribute.DataSize > MaxAttributeDataSize)
        {
            return new Result<byte[]>(new Error(
                $"MFT record {file.Number} attribute type 0x{type:x} has invalid size"));
        }

        var runs = file.GetRuns(type, name);
        if (runs.Any(x => x.Lcn.HasValue && x.Lcn.Value + x.Length > ClusterCount))
        {
            return new Result<byte[]>(new Error(
                $"MFT record {file.Number} attribute type 0x{type:x} uses clusters outside of file system"));
        }

        var bytes = new byte[dataAttribute.DataSize];
        var initializedSize = Math.Clamp(dataAttribute.InitializedSize, 0, bytes.Length);
        try
        {
            await Volume.ReadData(runs, 0, bytes, 0, (int)initializedSize, token);
        }
        catch (IOException e)
        {
            return new Result<byte[]>(new Error(
                $"MFT record {file.Number} attribute type 0x{type:x} can't be read: {e.Message}"));
        }

        return new Result<byte[]>(bytes);
    }
}

/// <summary>
/// File with base record and extension records.
/// </summary>
public class NtfsFile(NtfsFileRecord baseRecord)
{
    private readonly List<NtfsFileRecord> _records = [baseRecord];

    public NtfsFileRecord BaseRecord { get; } = baseRecord;
    public long Number => BaseRecord.Number;
    public IReadOnlyList<NtfsFileRecord> Records => _records;

    public void AddExtension(NtfsFileRecord record) => _records.Add(record);

    /// <summary>
    /// Get attributes with type and name in base record and extension records ordered by start vcn.
    /// </summary>
    public IEnumerable<(NtfsFileRecord Record, NtfsAttribute Attribute)> GetAttributes(uint type,
        string name = "") =>
        _records.SelectMany(r => r.Attributes.Where(a => a.Type == type && a.Name == name).Select(a => (r, a)))
            .OrderBy(x => x.a.StartVcn);

    public bool HasAttribute(uint type) => _records.Any(r => r.Attributes.Any(a => a.Type == type));

    /// <summary>
    /// Get runs of non-resident attribute combined from all segments ordered by vcn.
    /// </summary>
    public List<NtfsRun> GetRuns(uint type, string name = "") =>
        GetAttributes(type, name).Where(x => x.Attribute.IsNonResident).SelectMany(x => x.Attribute.Runs)
            .OrderBy(x => x.Vcn).ToList();
}
