using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga;
using Hst.Amiga.Extensions;
using Hst.Amiga.FileSystems;
using Hst.Amiga.FileSystems.SmartFileSystem;
using Hst.Amiga.RigidDiskBlocks;
using Hst.Amiga.RigidDiskBlocks.Partitioning;
using Hst.Core;
using Hst.Imager.Core.Commands.RdbCommands;

namespace Hst.Imager.Core.FileSystems.VolumeNames;

/// <summary>
/// Validates, reads and changes volume name of Fast File System (DOS0-DOS7), PFS3 (PFS3 and PDS3) and Smart File
/// System (SFS0) in rigid disk block partitions without formatting them.
/// </summary>
public static class AmigaVolumeNames
{
    public const int MaxLength = 30;

    private const int SectorSize = 512;

    // fast file system root block
    private const int FfsTypeHeader = 2;
    private const int FfsSecTypeRoot = 1;
    private const int FfsChecksumOffset = 0x14;
    private const int FfsNameOffsetFromEnd = 0x50;

    // pfs3 root block is after 2 boot blocks and name is stored in 32 bytes with length
    private const int Pfs3RootBlockSector = 2;
    private const int Pfs3NameOffset = 0x14;
    private const int Pfs3NameSize = 32;

    // smart file system root block and object container with root directory object
    private const int SfsBlockSizeOffset = 0x34;
    private const int SfsRootObjectContainerOffset = 0x68;
    private const uint SfsObjectContainerId = 0x4f424a43;
    private const int SfsChecksumOffset = 4;
    private const int SfsNameOffset = 24 + 25;
    private const int SfsRootInfoSize = 36;

    /// <summary>
    /// Volume name block with offset of block in stream and name in it.
    /// </summary>
    private record NameBlock(long Offset, byte[] Bytes, string Name);

    /// <summary>
    /// Validate volume name.
    /// </summary>
    public static Result Validate(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return new Result(new Error("Volume name is required"));
        }

        if (name.Length > MaxLength)
        {
            return new Result(new Error($"Volume name '{name}' is longer than {MaxLength} characters"));
        }

        return name.Any(x => x > 0xff || char.IsControl(x) || x is ':' or '/')
            ? new Result(new Error(
                $"Volume name '{name}' can only contain ISO-8859-1 characters and can't contain ':' or '/'"))
            : new Result();
    }

    /// <summary>
    /// Read volume name of partition. Returns error, if partition isn't formatted or its file system isn't supported.
    /// </summary>
    public static async Task<Result<string>> Read(Stream stream, PartitionBlock partitionBlock,
        CancellationToken token)
    {
        var blockResult = await ReadNameBlock(stream, partitionBlock, token);
        return blockResult.IsFaulted
            ? new Result<string>(blockResult.Error)
            : new Result<string>(blockResult.Value.Name);
    }

    /// <summary>
    /// Change volume name of partition.
    /// </summary>
    public static async Task<Result> Change(Stream stream, PartitionBlock partitionBlock, string name,
        CancellationToken token)
    {
        var validateResult = Validate(name);
        if (validateResult.IsFaulted)
        {
            return validateResult;
        }

        var blockResult = await ReadNameBlock(stream, partitionBlock, token);
        if (blockResult.IsFaulted)
        {
            return new Result(blockResult.Error);
        }

        if (IsSfs(partitionBlock))
        {
            // mounting finishes an interrupted transaction, which can overwrite block with name
            try
            {
                await using var volume = await SmartFileSystemVolume.Mount(stream, partitionBlock);
            }
            catch (Exception e)
            {
                return new Result(new Error($"Smart File System can't be mounted: {e.Message}"));
            }

            blockResult = await ReadNameBlock(stream, partitionBlock, token);
            if (blockResult.IsFaulted)
            {
                return new Result(blockResult.Error);
            }
        }

        var block = blockResult.Value;
        var nameBytes = AmigaTextHelper.GetBytes(name);
        var updateResult = IsSfs(partitionBlock)
            ? UpdateSfs(block.Bytes, nameBytes)
            : IsPfs3(partitionBlock)
                ? UpdatePfs3(block.Bytes, nameBytes)
                : UpdateFfs(block.Bytes, nameBytes);
        if (updateResult.IsFaulted)
        {
            return updateResult;
        }

        stream.Seek(block.Offset, SeekOrigin.Begin);
        await stream.WriteAsync(block.Bytes, CancellationToken.None);
        await stream.FlushAsync(CancellationToken.None);
        return new Result();
    }

    private static bool IsPfs3(PartitionBlock partitionBlock) =>
        FileSystemHelper.IsPfs3DosType(partitionBlock.DosType);

    private static bool IsSfs(PartitionBlock partitionBlock) => partitionBlock.DosType[0] == 'S';

    private static async Task<Result<NameBlock>> ReadNameBlock(Stream stream, PartitionBlock partitionBlock,
        CancellationToken token)
    {
        if (!RdbPartitionFileSystemHelper.IsSupported(partitionBlock.DosType))
        {
            return new Result<NameBlock>(new Error(
                $"Volume name can't be changed for DOS type '{partitionBlock.DosType.FormatDosType()}'. Supported DOS types are DOS0-DOS7, PFS3, PDS3 and SFS0"));
        }

        if (!await RdbPartitionFileSystemHelper.HasFileSystem(stream, partitionBlock))
        {
            return new Result<NameBlock>(new Error($"Partition '{partitionBlock.DriveName}' is not formatted"));
        }

        if (IsSfs(partitionBlock))
        {
            return await ReadSfs(stream, partitionBlock, token);
        }

        return IsPfs3(partitionBlock)
            ? await ReadPfs3(stream, partitionBlock, token)
            : await ReadFfs(stream, partitionBlock, token);
    }

    private static async Task<byte[]> ReadBlock(Stream stream, long offset, int size, CancellationToken token)
    {
        var bytes = new byte[size];
        stream.Seek(offset, SeekOrigin.Begin);
        return await stream.ReadAtLeastAsync(bytes, size, false, token) < size ? null : bytes;
    }

    private static bool IsBlockSizeValid(long blockSize) =>
        blockSize is >= SectorSize and <= 65536 && blockSize % SectorSize == 0;

    private static async Task<Result<NameBlock>> ReadFfs(Stream stream, PartitionBlock partitionBlock,
        CancellationToken token)
    {
        long blockSize = partitionBlock.FileSystemBlockSize;
        if (!IsBlockSizeValid(blockSize))
        {
            return new Result<NameBlock>(new Error($"Invalid file system block size '{blockSize}'"));
        }

        // root block is in the middle of partition
        var rootBlock = PartitionGeometry.GetSize(partitionBlock) / SectorSize / 2 / (blockSize / SectorSize);
        var offset = PartitionGeometry.GetStartOffset(partitionBlock) + rootBlock * blockSize;
        var bytes = await ReadBlock(stream, offset, (int)blockSize, token);
        if (bytes == null || BinaryPrimitives.ReadInt32BigEndian(bytes) != FfsTypeHeader ||
            BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(bytes.Length - 4)) != FfsSecTypeRoot ||
            BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(FfsChecksumOffset)) !=
            ChecksumHelper.CalculateChecksum(bytes, FfsChecksumOffset))
        {
            return new Result<NameBlock>(new Error(
                $"Partition '{partitionBlock.DriveName}' doesn't have a valid Fast File System root block"));
        }

        var nameOffset = bytes.Length - FfsNameOffsetFromEnd;
        return new Result<NameBlock>(new NameBlock(offset, bytes,
            AmigaTextHelper.GetString(bytes, nameOffset + 1, Math.Min(bytes[nameOffset], (byte)MaxLength))));
    }

    private static Result UpdateFfs(byte[] bytes, byte[] name)
    {
        WriteNameWithLength(bytes.AsSpan(bytes.Length - FfsNameOffsetFromEnd, MaxLength + 1), name);
        ChecksumHelper.UpdateChecksum(bytes, FfsChecksumOffset);
        return new Result();
    }

    private static async Task<Result<NameBlock>> ReadPfs3(Stream stream, PartitionBlock partitionBlock,
        CancellationToken token)
    {
        var offset = PartitionGeometry.GetStartOffset(partitionBlock) + Pfs3RootBlockSector * SectorSize;
        var bytes = await ReadBlock(stream, offset, SectorSize, token);
        if (bytes == null || bytes[0] != 'P' || bytes[2] != 'S' || bytes[1] is not ((byte)'F' or (byte)'D'))
        {
            return new Result<NameBlock>(new Error(
                $"Partition '{partitionBlock.DriveName}' doesn't have a valid PFS3 root block"));
        }

        return new Result<NameBlock>(new NameBlock(offset, bytes, AmigaTextHelper.GetString(bytes,
            Pfs3NameOffset + 1, Math.Min(bytes[Pfs3NameOffset], (byte)(Pfs3NameSize - 1)))));
    }

    private static Result UpdatePfs3(byte[] bytes, byte[] name)
    {
        WriteNameWithLength(bytes.AsSpan(Pfs3NameOffset, Pfs3NameSize), name);
        return new Result();
    }

    private static void WriteNameWithLength(Span<byte> destination, byte[] name)
    {
        destination.Clear();
        destination[0] = (byte)name.Length;
        name.CopyTo(destination[1..]);
    }

    private static async Task<Result<NameBlock>> ReadSfs(Stream stream, PartitionBlock partitionBlock,
        CancellationToken token)
    {
        var error = new Error($"Partition '{partitionBlock.DriveName}' doesn't have a valid Smart File System");
        var startOffset = PartitionGeometry.GetStartOffset(partitionBlock);
        var rootBytes = await ReadBlock(stream, startOffset, SectorSize, token);
        if (rootBytes == null)
        {
            return new Result<NameBlock>(error);
        }

        long blockSize = BinaryPrimitives.ReadUInt32BigEndian(rootBytes.AsSpan(SfsBlockSizeOffset));
        long blockNumber = BinaryPrimitives.ReadUInt32BigEndian(rootBytes.AsSpan(SfsRootObjectContainerOffset));
        if (!IsBlockSizeValid(blockSize) || blockNumber == 0 ||
            (blockNumber + 1) * blockSize > PartitionGeometry.GetSize(partitionBlock))
        {
            return new Result<NameBlock>(error);
        }

        var offset = startOffset + blockNumber * blockSize;
        var bytes = await ReadBlock(stream, offset, (int)blockSize, token);
        if (bytes == null || BinaryPrimitives.ReadUInt32BigEndian(bytes) != SfsObjectContainerId ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8)) != blockNumber ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(SfsChecksumOffset)) != CalculateSfsChecksum(bytes))
        {
            return new Result<NameBlock>(error);
        }

        var nameLength = bytes.AsSpan(SfsNameOffset, bytes.Length - SfsRootInfoSize - SfsNameOffset).IndexOf((byte)0);
        return nameLength < 0
            ? new Result<NameBlock>(error)
            : new Result<NameBlock>(new NameBlock(offset, bytes,
                AmigaTextHelper.GetString(bytes, SfsNameOffset, nameLength)));
    }

    /// <summary>
    /// Update name of root directory object, which is followed by its comment.
    /// </summary>
    private static Result UpdateSfs(byte[] bytes, byte[] name)
    {
        var area = bytes.AsSpan(SfsNameOffset, bytes.Length - SfsRootInfoSize - SfsNameOffset);
        var commentOffset = area.IndexOf((byte)0) + 1;
        var commentLength = area[commentOffset..].IndexOf((byte)0);
        if (commentLength < 0 || name.Length + commentLength + 2 > area.Length)
        {
            return new Result(new Error("Smart File System root directory doesn't have room for volume name"));
        }

        var comment = area.Slice(commentOffset, commentLength).ToArray();
        area[..(commentOffset + commentLength + 1)].Clear();
        name.CopyTo(area);
        comment.CopyTo(area[(name.Length + 1)..]);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(SfsChecksumOffset), CalculateSfsChecksum(bytes));
        return new Result();
    }

    private static uint CalculateSfsChecksum(byte[] bytes)
    {
        uint checksum = 1;
        for (var i = 0; i < bytes.Length; i += 4)
        {
            if (i != SfsChecksumOffset)
            {
                checksum = unchecked(checksum + BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(i)));
            }
        }

        return unchecked(0 - checksum);
    }
}
