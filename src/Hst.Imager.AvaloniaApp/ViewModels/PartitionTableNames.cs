using Hst.Imager.Core.Commands;

namespace Hst.Imager.AvaloniaApp.ViewModels;

/// <summary>
/// Names, abbreviations and colors of partition tables shown in partition layouts.
/// </summary>
public static class PartitionTableNames
{
    /// <summary>
    /// Abbreviation of partition table, e.g. RDB for rigid disk block.
    /// </summary>
    public static string GetAbbreviation(PartitionTableType tableType) => tableType switch
    {
        PartitionTableType.MasterBootRecord => "MBR",
        PartitionTableType.GuidPartitionTable => "GPT",
        PartitionTableType.RigidDiskBlock => "RDB",
        _ => string.Empty
    };

    /// <summary>
    /// Color of partition table used to show partitions belonging to it, which differs from file system colors.
    /// </summary>
    public static string GetColor(PartitionTableType tableType) => tableType switch
    {
        PartitionTableType.MasterBootRecord => "#2F7FD0",
        PartitionTableType.GuidPartitionTable => "#0F8F9E",
        PartitionTableType.RigidDiskBlock => "#C2456E",
        _ => "#8A8A8A"
    };

    /// <summary>
    /// Name of partition table, e.g. Rigid Disk Block.
    /// </summary>
    public static string GetName(PartitionTableType tableType) => tableType switch
    {
        PartitionTableType.MasterBootRecord => "Master Boot Record",
        PartitionTableType.GuidPartitionTable => "Guid Partition Table",
        PartitionTableType.RigidDiskBlock => "Rigid Disk Block",
        _ => string.Empty
    };
}
