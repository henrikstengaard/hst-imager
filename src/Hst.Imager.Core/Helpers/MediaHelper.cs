using DiscUtils;
using DiscUtils.Partitions;
using DiscUtils.Streams;
using Hst.Amiga.RigidDiskBlocks;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.Extensions;
using Hst.Imager.Core.MagicBytes;
using Hst.Imager.Core.UaeMetadatas;

namespace Hst.Imager.Core.Helpers
{
    public static class MediaHelper
    {
        public static async Task<VirtualDisk> ResolveVirtualDisk(Media media)
        {
            if (media is DiskMedia diskMedia)
            {
                return diskMedia.GetVirtualDisk();
            }
            
            if (media.Type == Media.MediaType.Raw)
            {
                return media.Size == 0
                    ? throw new ArgumentException("Unable to resolve virtual disk for media with size 0", nameof(media))
                    : new DiscUtils.Raw.Disk(media.Stream, Ownership.None);
            }

            if (media.Type != Media.MediaType.CompressedRaw && media.Type != Media.MediaType.CompressedVhd)
            {
                throw new NotSupportedException($"Unable to resolve disk media type '{media.Type}'");
            }

            // read first chunk from compressed stream
            var firstChunk = new byte[1024 * 1024];
            await media.Stream.FillAsync(firstChunk, 0, firstChunk.Length);

            // return compressed vhd, if first chunk is vhd data type
            if (MagicBytesRegister.Instance.TryResolve(firstChunk, out var dataType) &&
                dataType == DataType.Vhd)
            {
                return CompressedVhd(media.Stream, firstChunk);
            }
            
            // return compressed img
            return CompressedImg(media.Stream, firstChunk);
        }

        private static VirtualDisk CompressedVhd(Stream stream, byte[] firstChunk) => 
            new DiscUtils.Vhd.Disk(new MemoryStream(firstChunk), Ownership.None);

        private static VirtualDisk CompressedImg(Stream stream, byte[] firstChunk) => 
            new DiscUtils.Raw.Disk(new MemoryStream(firstChunk), Ownership.None);
        
        public static Media GetMediaWithPiStormRdbSupport(ICommandHelper commandHelper, Media media, string path)
        {
            var pathResult = commandHelper.ResolveMedia(path);
            if (pathResult.IsFaulted)
            {
                return media;
            }
            
            var piStormRdbMediaResult = GetPiStormRdbMedia(
                media, pathResult.Value.FileSystemPath, pathResult.Value.DirectorySeparatorChar);

            return piStormRdbMediaResult.HasPiStormRdb ? piStormRdbMediaResult.Media : media;
        }

        /// <summary>
        /// Get partition table and number of PiStorm Rigid Disk Block partitions in guid partition table and master boot
        /// record of media, e.g. "mbr" and 2. Partitions present in both are only returned for guid partition table.
        /// </summary>
        public static IReadOnlyList<(string PartitionTable, int PartitionNumber)> GetPiStormRdbPartitions(Media media)
        {
            using var disk = new DiscUtils.Raw.Disk(media.Stream, Ownership.None);

            var partitions = new List<(string PartitionTable, int PartitionNumber)>();
            var firstSectors = new HashSet<long>();

            foreach (var partitionTable in new[] { "gpt", "mbr" })
            {
                DiscUtils.Partitions.PartitionTable diskPartitionTable;
                try
                {
                    diskPartitionTable = partitionTable == "gpt"
                        ? new GuidPartitionTable(disk)
                        : new BiosPartitionTable(disk);
                }
                catch (Exception)
                {
                    // partition table doesn't exist or is damaged
                    continue;
                }

                for (var i = 0; i < diskPartitionTable.Partitions.Count; i++)
                {
                    var partitionInfo = diskPartitionTable.Partitions[i];
                    var isPiStormRdb = partitionTable == "gpt"
                        ? partitionInfo.GuidType == Constants.GuidPartitionTypes.PiStormRdb
                        : partitionInfo.BiosType == Constants.BiosPartitionTypes.PiStormRdb;

                    if (isPiStormRdb && firstSectors.Add(partitionInfo.FirstSector))
                    {
                        partitions.Add((partitionTable, i + 1));
                    }
                }
            }

            return partitions;
        }

        /// <summary>
        /// Get PiStorm Rigid Disk Block media from media.
        /// </summary>
        /// <param name="media">Media used to get pistorm rdb from.</param>
        /// <param name="fileSystemPath">File system path used to get pistorm rdb from.</param>
        /// <param name="directorySeparatorChar"></param>
        /// <returns>PiStormRdb media result with PiStormRdb media, if master boot record partition type is 0x76 or guid partition table partition type is 3F82EEBC-87C9-4097-8165-89D6540557C0. Otherwise media is returned.</returns>
        public static PiStormRdbMediaResult GetPiStormRdbMedia(Media media, string fileSystemPath,
            string directorySeparatorChar)
        {
            if (media is PiStormRdbMedia)
            {
                return new PiStormRdbMediaResult
                {
                    HasPiStormRdb = true,
                    Media = media,
                    FileSystemPath = fileSystemPath
                };
            }

            var noPiStormRdbMediaResult = new PiStormRdbMediaResult
            {
                HasPiStormRdb = false,
                Media = media,
                FileSystemPath = fileSystemPath
            };

            var parts = (fileSystemPath ?? string.Empty).Split(new[] { directorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length < 2 || !int.TryParse(parts[1], out var partitionNumber) || partitionNumber < 1)
            {
                return noPiStormRdbMediaResult;
            }

            var partitionTable = parts[0].ToLowerInvariant();
            if (partitionTable != "mbr" && partitionTable != "gpt")
            {
                return noPiStormRdbMediaResult;
            }

            using var disk = new DiscUtils.Raw.Disk(media.Stream, Ownership.None);

            DiscUtils.Partitions.PartitionTable diskPartitionTable;
            try
            {
                diskPartitionTable = partitionTable == "gpt"
                    ? new GuidPartitionTable(disk)
                    : new BiosPartitionTable(disk);
            }
            catch (Exception)
            {
                return noPiStormRdbMediaResult;
            }

            if (partitionNumber > diskPartitionTable.Partitions.Count)
            {
                return noPiStormRdbMediaResult;
            }

            var partitionInfo = diskPartitionTable.Partitions[partitionNumber - 1];

            var isPiStormRdb = partitionTable == "gpt"
                ? partitionInfo.GuidType == Constants.GuidPartitionTypes.PiStormRdb
                : partitionInfo.BiosType == Constants.BiosPartitionTypes.PiStormRdb;

            if (!isPiStormRdb)
            {
                return noPiStormRdbMediaResult;
            }

            var partitionOffset = partitionInfo.FirstSector * disk.SectorSize;
            var partitionSize = partitionInfo.SectorCount * disk.SectorSize;

            var partitionStream = new VirtualStream(media.Stream, partitionOffset, partitionSize, partitionSize);

            var piStormRdbMediaPath = string.Join(directorySeparatorChar, parts.Take(2));
            var piStormRdbMedia = CreatePiStormRdbMedia(media, piStormRdbMediaPath, partitionNumber, partitionStream);

            return new PiStormRdbMediaResult
            {
                HasPiStormRdb = true,
                Media = piStormRdbMedia,
                FileSystemPath = string.Join(directorySeparatorChar, parts.Skip(2))
            };
        }

        private static Media CreatePiStormRdbMedia(Media media, string piStormRdbMediaPath, int partitionNumber,
            Stream stream)
        {
            var type = media.Type == Media.MediaType.CompressedRaw || media.Type == Media.MediaType.CompressedVhd
                ? Media.MediaType.CompressedRaw
                : Media.MediaType.Raw;

            return new PiStormRdbMedia(
                Path.Combine(media.Path, piStormRdbMediaPath), 
                partitionNumber,
                string.Concat("Partition #", partitionNumber, ", ", Constants.FileSystemNames.PiStormRdb),
                type,
                false,
                stream, 
                false,
                media);
        }

        public static async Task<RigidDiskBlock> ReadRigidDiskBlockFromMedia(Media media)
        {
            var stream = GetStreamFromMedia(media);

            stream.Position = 0;
            
            return await RigidDiskBlockReader.Read(stream);
        }

        public static async Task WriteRigidDiskBlockToMedia(Media media, RigidDiskBlock rigidDiskBlock)
        {
            var stream = GetStreamFromMedia(media);

            stream.Position = 0;

            await RigidDiskBlockWriter.WriteBlock(rigidDiskBlock, stream);
        }

        public static Stream GetStreamFromMedia(Media media)
        {
            if (media is PiStormRdbMedia piStormRdbMedia)
            {
                return piStormRdbMedia.Stream;
            }

            if (media is DiskMedia diskMedia)
            {
                return diskMedia.Stream;
            }

            return media.Stream;
        }
        
        public static async Task<Result<Tuple<long, long>>> GetStartOffsetAndSize(ICommandHelper commandHelper, Media media, string path)
        {
            // return start offset 0 and media size if media has size 0, media is compressed raw or compressed vhd
            if (media.Size == 0 ||
                media.Type == Media.MediaType.CompressedRaw ||
                media.Type == Media.MediaType.CompressedVhd)
            {
                return new Result<Tuple<long, long>>(new Tuple<long, long>(0, media.Size));
            }

            // read disk info
            var diskInfo = await commandHelper.ReadDiskInfo(media);            
            
            var pathComponents = string.IsNullOrEmpty(path)
                ? []
                : path.Split(new []{'\\', '/'}, StringSplitOptions.RemoveEmptyEntries).ToArray();

            if (pathComponents.Length == 0)
            {
                return new Result<Tuple<long, long>>(new Tuple<long, long>(0, diskInfo.Size));
            }

            var partitionTablePathComponent = pathComponents[0].ToLower();
            
            switch (partitionTablePathComponent)
            {
                case "gpt":
                    if (diskInfo.GptPartitionTablePart == null)
                    {
                        return new Result<Tuple<long, long>>(new Error("Guid Partition Table not found"));
                    }

                    return pathComponents.Length == 1
                        ? new Result<Tuple<long, long>>(new Tuple<long, long>(0, diskInfo.GptPartitionTablePart.Size))
                        : GetPartitionStartOffsetAndSize(path, pathComponents.Skip(1).ToArray(), diskInfo.GptPartitionTablePart);
                case "mbr":
                    if (diskInfo.MbrPartitionTablePart == null)
                    {
                        return new Result<Tuple<long, long>>(new Error("Master Boot Record not found"));
                    }

                    return pathComponents.Length == 1
                        ? new Result<Tuple<long, long>>(new Tuple<long, long>(0, diskInfo.MbrPartitionTablePart.Size))
                        : GetPartitionStartOffsetAndSize(path, pathComponents.Skip(1).ToArray(), diskInfo.MbrPartitionTablePart);
                case "rdb":
                    if (diskInfo.RdbPartitionTablePart == null)
                    {
                        return new Result<Tuple<long, long>>(new Error("Rigid Disk Block not found"));
                    }

                    return pathComponents.Length == 1
                        ? new Result<Tuple<long, long>>(new Tuple<long, long>(0, diskInfo.RdbPartitionTablePart.Size))
                        : GetPartitionStartOffsetAndSize(path, pathComponents.Skip(1).ToArray(), diskInfo.RdbPartitionTablePart);
                default:
                    return new Result<Tuple<long, long>>(new Error($"Unsupported path '{path}'"));
            }
        }
        
        private static Result<Tuple<long, long>> GetPartitionStartOffsetAndSize(string path, string[] pathComponents,
            PartitionTablePart partitionTablePart)
        {
            if (pathComponents.Length == 0)
            {
                return new Result<Tuple<long, long>>(new Error($"Partition number not found in path '{path}'"));
            }
            
            if (pathComponents.Length > 1 ||
                !int.TryParse(pathComponents[0], out var partitionNumber))
            {
                return new Result<Tuple<long, long>>(new Error($"Invalid partition number in path '{path}'"));
            }

            var partition = partitionTablePart.Parts.FirstOrDefault(x => x.PartitionNumber == partitionNumber);
            
            return partition == null 
                ? new Result<Tuple<long, long>>(new Error($"Partition number {partitionNumber} not found"))
                : new Result<Tuple<long, long>>(new Tuple<long, long>(partition.StartOffset, partition.Size));
        }
        
        public static bool IsVhd(string path) => path.EndsWith(".vhd", StringComparison.OrdinalIgnoreCase);

        public static bool IsZip(string path) => path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

        public static bool IsGZip(string path) => path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Get vhd size increased to next sector size, if size is not dividable by 512.
        /// </summary>
        public static long GetVhdSize(long size) => size % 512 != 0 ? size + (512 - size % 512) : size;

        public static async Task<LocalDirectoryMedia> CreateLocalDirectoryMediaFromPath(string path,
            UaeMetadata uaeMetadata, UaeMetadataHelper uaeMetadataHelper)
        {
            var fullPath = PathHelper.GetFullPath(path);
        
            var pathComponents = PathHelper.Split(fullPath);
        
            if (pathComponents.Length == 0)
            {
                throw new ArgumentException($"Invalid path '{path}'");
            }
        
            var uaeMetadataEntry = await uaeMetadataHelper.GetUaeMetadataEntry(
                uaeMetadata, pathComponents);
            var hasUaeMetadata = uaeMetadataEntry is { UaeMetadataExists: true };

            var localDirectoryPathComponents = hasUaeMetadata ? uaeMetadataEntry.NormalPathComponents : pathComponents;

            var localDirectoryPath = string.Empty;
            for(var i = 1; i <= localDirectoryPathComponents.Length; i++)
            {
                var dirPath = Path.Combine(localDirectoryPathComponents.Take(i).ToArray());
                if (!Directory.Exists(dirPath))
                {
                    break;
                }
                localDirectoryPath = dirPath;
            }
        
            if (string.IsNullOrEmpty(localDirectoryPath))
            {
                throw new ArgumentException($"Invalid path '{path}' results in no existing local directory path");
            }
        
            return new LocalDirectoryMedia(localDirectoryPath, hasUaeMetadata
                ? uaeMetadataEntry.UaePathComponents[^1] : pathComponents[^1]);
        }
    }

    public class PiStormRdbMediaResult
    {
        public bool HasPiStormRdb { get; set; }
        public Media Media { get; set; }
        public string FileSystemPath { get; set; }
    }
}
