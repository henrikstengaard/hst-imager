# FAT file system

The FAT file system was originally developed by Microsoft for the MS-DOS operating system.
It has since been adopted by various other operating systems and is widely used for removable storage devices such as USB flash drives and memory cards.

This document describes the on-disk layout of FAT12, FAT16 and FAT32. For the FAT32 formatter and the FSInfo sector, see [readme.md](readme.md).

## Layout

The FAT file system consists of three main areas:
- Reserved area: Contains the boot sector and other reserved sectors.
- FAT area: File Allocation Table with cluster status and pointer to next cluster in chain.
- Data area: Contains the file and directory data.

```
|----------|--------------------------|-------------------------------------------------------------|
| Reserved |           FAT            |                            Data                             |
|   Area   |           Area           |                            Area                             |
|----------|--------------------------|-------------------------------------------------------------|
```

## Variants

The FAT file system comes in three main variants: FAT12, FAT16, and FAT32, each with different characteristics and limitations.

| FAT variant | FAT entry size | Number of clusters   | Cluster sizes | Max. volume size  | Max. file size |
|-------------|----------------|----------------------|---------------|-------------------|----------------|
| FAT12       | 12 bits        | 1 - 4,084            | 512 B - 8 KB  | 32 MB             | 16 MB          |
| FAT16       | 16 bits        | 4,085 - 65,524       | 512 B - 32 KB | 2 GB (up to 4 GB) | 2 GB           |
| FAT32       | 28 bits        | 65,525 - 268,435,445 | 512 B - 32 KB | 2 TB (up to 8 TB) | 4 GB           |

Maximum volume size = number of clusters * cluster size, e.g. 65,536 clusters * 32 KB = 2 GB for FAT16.

FAT32 requires at least 65,525 clusters, so the smallest FAT32 volume is about 32 MB with 512 byte clusters. Some tools, e.g. Windows, refuse to format smaller volumes than that with FAT32 or pick larger minimum sizes.

Theoretically FAT32 can support volumes up to 16 TB with 64 KB cluster size, but MBR and Windows limits it to 2 TB.

The FAT type is determined only by the number of clusters in the data area (see [Calculations](#calculations)), not by the file system type string in the boot sector:
- FAT12: Less than 4,085 clusters.
- FAT16: 4,085 to 65,524 clusters.
- FAT32: 65,525 clusters or more.

### FAT12 and FAT16

The FAT12 and FAT16 file systems has a fixed size root directory located in the start of the data area, before cluster 2:
```
|----------|--------------------------|-----------:-------------------------------------------------|
| Reserved |           FAT            |   Root    :                        Data                     |
|   Area   |           Area           | Directory :                        Area                     |
|----------|--------------------------|-----------:-------------------------------------------------|
```

The size of each area can be calculated in sectors using the following formulas:
- Reserved area: Number of reserved sectors.
- FAT area: Number of FATs * number of sectors per FAT.
- Root directory: (Number of root directory entries * size of each directory entry (32 bytes)) / bytes per sector, rounded up.
- Data area: Total sectors - reserved sectors - FAT sectors - root directory sectors.

### FAT32

The FAT32 file system is more flexible as the root directory is a regular cluster chain in the data area. The first cluster of the root directory is specified in the boot sector:
```
|----------|--------------------------|---:-----------:---------------------------------------------|
| Reserved |           FAT            |   :   Root    :                      Data                   |
|   Area   |           Area           |   : Directory :                      Area                   |
|----------|--------------------------|---:-----------:---------------------------------------------|
```

The size of each area can be calculated in sectors using the following formulas:
- Reserved area: Number of reserved sectors.
- FAT area: Number of FATs * number of sectors per FAT.
- Data area: Total sectors - reserved sectors - FAT sectors.

## Boot sector

The initial bytes of the boot sector has the following structure:

| Offset | Size in bytes | Type         | Field name             | Typical value(s) | Description                                                                                                                                                                                                                                                                                                                                                         |
|--------|---------------|--------------|------------------------|------------------|---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| 0x00   | 3             | Byte         | Jump boot (BS_jmpBoot) | 0xEB 0x3C 0x90   | Jump instruction over the BPB and EBPB to the boot code, e.g. EB 3C 90 disassembles to JMP SHORT 3C NOP (the 3C value may be different). The form E9 xx xx is also valid. The first sector is loaded into memory at 0x0000:0x7C00 and executed, so without this jump the processor would execute data. Windows and macOS require one of these jump forms even for non-bootable volumes. |
| 0x03   | 8             | ASCII String | OEM Name (BS_OEMName)  | MSWIN4.1         | Name of the system that formatted the volume, padded with spaces. The Microsoft FAT specification says the field is ignored by Microsoft FAT drivers, but recommends "MSWIN4.1" as some third party drivers check it. Other values seen are e.g. "MSDOS5.0", "mkdosfs" (Linux) and "FRDOS5.1" (FreeDOS).                                                               |

The boot sector ends with the signature 0x55 0xAA at offset 0x1FE.

### BIOS Parameter Block (BPB)

The BIOS Parameter Block (BPB) is a data structure embedded in the boot sector of a volume formatted with the FAT file system. It describes the volume's geometry and layout, which operating systems and boot loaders need to access the volume.

Key fields in the BPB are BPB_BytsPerSec (bytes per sector, typically 512), BPB_SecPerClus (sectors per cluster, a power of 2 from 1 to 128), BPB_NumFATs (number of FAT copies, usually 2 for redundancy) and BPB_TotSec32 (total sectors for larger volumes).

For FAT32, the extended fields BPB_FATSz32 specify the FAT size in sectors and BPB_RootClus the first cluster of the root directory, replacing the fixed root directory used by FAT12 and FAT16.

The BIOS Parameter Block (BPB) has the following structure:

| Offset | Size in bytes | Type   | Field name                              | Typical value(s)                         | Description                                                                                                                                                  |
|--------|---------------|--------|-----------------------------------------|------------------------------------------|--------------------------------------------------------------------------------------------------------------------------------------------------------------|
| 0x0B   | 2             | UInt16 | Bytes per sector (BPB_BytsPerSec)       | 512                                      | Number of bytes in each sector, the smallest unit for read/write operations. Valid values are 512, 1024, 2048 or 4096.                                       |
| 0x0D   | 1             | Byte   | Sectors per cluster (BPB_SecPerClus)    | 1, 2, 4, 8 (powers of 2 from 1 to 128)   | Number of sectors in one allocation unit (cluster).                                                                                                          |
| 0x0E   | 2             | UInt16 | Reserved sectors (BPB_RsvdSecCnt)       | 1 (FAT12/FAT16), 32 (FAT32)              | Number of sectors in the reserved area at the start of the volume, before the first FAT. Includes the boot sector, so it must be at least 1.                |
| 0x10   | 1             | Byte   | Number of FATs (BPB_NumFATs)            | 2                                        | Number of FAT copies on the volume, for redundancy and error recovery.                                                                                      |
| 0x11   | 2             | UInt16 | Root directory entries (BPB_RootEntCnt) | 512 (FAT16), 224 (1.44 MB floppy), 0 (FAT32) | Maximum number of 32 byte entries in the FAT12/FAT16 root directory. The root directory size is this value multiplied by 32 bytes. Must be 0 for FAT32. |
| 0x13   | 2             | UInt16 | Total sectors (BPB_TotSec16)            | -                                        | 16-bit total sector count for small volumes. Set to 0 if the 32-bit total sector count is used instead. Must be 0 for FAT32.                                 |
| 0x15   | 1             | Byte   | Media descriptor (BPB_Media)            | 0xF8 (fixed disks), 0xF0 (removable)     | Media type. Valid values are 0xF0 and 0xF8 - 0xFF. The low byte of FAT entry 0 must have the same value.                                                     |
| 0x16   | 2             | UInt16 | Sectors per FAT (BPB_FATSz16)           | -                                        | 16-bit number of sectors per FAT for FAT12/FAT16. Must be 0 for FAT32, which uses BPB_FATSz32 instead.                                                      |
| 0x18   | 2             | UInt16 | Sectors per track (BPB_SecPerTrk)       | 63 (common for hard disks)               | Sectors per track in the BIOS CHS geometry, used only for legacy interrupt 13h access.                                                                      |
| 0x1A   | 2             | UInt16 | Number of heads (BPB_NumHeads)          | 16 or 255 (common for hard disks)        | Number of heads in the BIOS CHS geometry, used only for legacy interrupt 13h access.                                                                        |
| 0x1C   | 4             | UInt32 | Hidden sectors (BPB_HiddSec)            | -                                        | Number of sectors before the start of the volume, e.g. the partition's start sector. 0 for media that are not partitioned, like floppies.                    |
| 0x20   | 4             | UInt32 | Total sectors (BPB_TotSec32)            | -                                        | 32-bit total sector count, used when BPB_TotSec16 is 0. Required for volumes with 65,536 sectors or more, and always used by FAT32.                         |

### Extended BIOS Parameter Block (EBPB)

The Extended BIOS Parameter Block (EBPB) follows the BPB at offset 0x24. It adds a volume serial number, volume label and file system type string, which help operating systems tell volumes apart.

It was introduced in DOS 4.0. For FAT12 and FAT16 it is 26 bytes, ending at offset 0x3D. For FAT32 it is 54 bytes, ending at offset 0x59, as FAT32 adds its own fields first.

The Extended BIOS Parameter Block (EBPB) for FAT12/FAT16 has the following structure:

| Offset | Size in bytes | Type         | Field name                           | Typical value(s)                               | Description                                                                                                                                                    |
|--------|---------------|--------------|--------------------------------------|------------------------------------------------|----------------------------------------------------------------------------------------------------------------------------------------------------------------|
| 0x24   | 1             | Byte         | Physical drive number (BS_DrvNum)    | 0x80 (hard disk), 0x00 (floppy)                | BIOS drive number used by boot code for interrupt 13h calls.                                                                                                   |
| 0x25   | 1             | Byte         | Reserved (BS_Reserved1)              | 0                                              | Reserved. Windows NT uses the lowest bits as flags to request a disk check, e.g. when the volume was not cleanly unmounted. Set to 0 when formatting.         |
| 0x26   | 1             | Byte         | Extended boot signature (BS_BootSig) | 0x29                                           | 0x29 indicates that the following three fields (volume serial number, volume label and file system type) are present.                                          |
| 0x27   | 4             | UInt32       | Volume serial number (BS_VolID)      | -                                              | Volume serial number, usually generated from the date and time of formatting.                                                                                 |
| 0x2B   | 11            | ASCII String | Volume label (BS_VolLab)             | "NO NAME    "                                  | Volume label, padded with spaces. Should match the volume label entry in the root directory, "NO NAME    " if there is none.                                  |
| 0x36   | 8             | ASCII String | File system type (BS_FilSysType)     | "FAT12   ", "FAT16   " or "FAT     "           | Informational only. It is not used to determine the FAT type, which is determined by the number of clusters.                                                   |

The Extended BIOS Parameter Block (EBPB) for FAT32 has the following structure:

| Offset | Size in bytes | Type         | Field name                           | Typical value(s) | Description                                                                                                                                                |
|--------|---------------|--------------|--------------------------------------|------------------|------------------------------------------------------------------------------------------------------------------------------------------------------------|
| 0x24   | 4             | UInt32       | Sectors per FAT (BPB_FATSz32)        | -                | 32-bit number of sectors per FAT. Used instead of BPB_FATSz16, which must be 0.                                                                           |
| 0x28   | 2             | UInt16       | FAT flags (BPB_ExtFlags)             | 0                | Bits 0-3 are the number of the active FAT, used only when mirroring is disabled. Bit 7 set disables mirroring, so only the active FAT is updated.         |
| 0x2A   | 2             | UInt16       | File system version (BPB_FSVer)      | 0                | High byte is the major and low byte the minor version. Must be 0:0.                                                                                         |
| 0x2C   | 4             | UInt32       | Root cluster (BPB_RootClus)          | 2                | First cluster of the root directory. Usually 2, the first cluster of the data area.                                                                        |
| 0x30   | 2             | UInt16       | FSInfo sector (BPB_FSInfo)           | 1                | Sector number of the FSInfo sector in the reserved area, which holds the free cluster count and the next free cluster hint.                                |
| 0x32   | 2             | UInt16       | Backup boot sector (BPB_BkBootSec)   | 6                | Sector number of the backup copy of the boot sector in the reserved area. 0 if there is no backup.                                                         |
| 0x34   | 12            | Byte         | Reserved (BPB_Reserved)              | 0                | Reserved, must be 0.                                                                                                                                        |
| 0x40   | 1             | Byte         | Physical drive number (BS_DrvNum)    | 0x80             | Same as for FAT12/FAT16, at a different offset.                                                                                                           |
| 0x41   | 1             | Byte         | Reserved (BS_Reserved1)              | 0                | Same as for FAT12/FAT16, at a different offset.                                                                                                           |
| 0x42   | 1             | Byte         | Extended boot signature (BS_BootSig) | 0x29             | Same as for FAT12/FAT16, at a different offset.                                                                                                           |
| 0x43   | 4             | UInt32       | Volume serial number (BS_VolID)      | -                | Same as for FAT12/FAT16, at a different offset.                                                                                                           |
| 0x47   | 11            | ASCII String | Volume label (BS_VolLab)             | "NO NAME    "    | Same as for FAT12/FAT16, at a different offset.                                                                                                           |
| 0x52   | 8             | ASCII String | File system type (BS_FilSysType)     | "FAT32   "       | Same as for FAT12/FAT16, at a different offset.                                                                                                           |

## File allocation table

The FAT has one entry per cluster. Cluster numbers start at 2, the first cluster of the data area. Entries 0 and 1 are reserved: entry 0 holds the media descriptor in its low byte with the remaining bits set, and entry 1 holds an end of chain marker (FAT16 and FAT32 use its top bits as clean shutdown and no disk errors flags).

The entry for a cluster either marks the cluster as free, bad or the last in its chain, or holds the number of the next cluster in the chain:

| Meaning                 | FAT12         | FAT16           | FAT32                   |
|-------------------------|---------------|-----------------|-------------------------|
| Free cluster            | 0x000         | 0x0000          | 0x0000000               |
| Reserved                | 0x001         | 0x0001          | 0x0000001               |
| Next cluster in chain   | 0x002 - 0xFF6 | 0x0002 - 0xFFF6 | 0x0000002 - 0xFFFFFF6   |
| Bad cluster             | 0xFF7         | 0xFFF7          | 0xFFFFFF7               |
| End of chain            | 0xFF8 - 0xFFF | 0xFFF8 - 0xFFFF | 0xFFFFFF8 - 0xFFFFFFF   |

FAT entries are stored little endian:
- FAT12: Entries are 12 bits packed into 1.5 bytes. The entry for cluster N is the 16-bit value at byte offset N * 3 / 2 (rounded down). For even N it is the low 12 bits, for odd N it is the high 12 bits.
- FAT16: The entry for cluster N is the 16-bit value at byte offset N * 2.
- FAT32: The entry for cluster N is the 32-bit value at byte offset N * 4. Only the low 28 bits are used. The high 4 bits are reserved and must be preserved when an entry is changed, so mask entries with 0x0FFFFFFF when reading.

A FAT can have more entries than the volume has clusters, as it is a whole number of sectors. Entries beyond the last cluster (count of clusters + 1) are not used.

## Directory entries

A directory is a list of 32 byte entries. The FAT12/FAT16 root directory has a fixed location and size, all other directories (including the FAT32 root directory) are cluster chains in the data area.

The only difference between FAT16 and FAT32 directory entries is that offset 0x14, which is reserved in FAT12/FAT16, holds the high 16 bits of the first cluster number in FAT32, as cluster numbers are 28 bits.

## Calculations

Number of sectors in the FAT12/FAT16 root directory is calculated as follows (0 for FAT32):
```
RootDirSectors = ((BPB_RootEntCnt * 32) + (BPB_BytsPerSec - 1)) / BPB_BytsPerSec;
```

Number of sectors per FAT is determined by the following formula:
```
If(BPB_FATSz16 != 0)
    FATSz = BPB_FATSz16;
Else
    FATSz = BPB_FATSz32;
```

First data sector of the volume is calculated as follows:
```
FirstDataSector = BPB_RsvdSecCnt + (BPB_NumFATs * FATSz) + RootDirSectors;
```

First sector of cluster N is calculated as follows:
```
FirstSectorOfCluster = ((N - 2) * BPB_SecPerClus) + FirstDataSector;
```

Total number of sectors in the volume is calculated as follows:
```
If(BPB_TotSec16 != 0)
    TotSec = BPB_TotSec16;
Else
    TotSec = BPB_TotSec32;
```

Number of data sectors is calculated as follows:
```
DataSec = TotSec - (BPB_RsvdSecCnt + (BPB_NumFATs * FATSz) + RootDirSectors);
```

Count of clusters in the data area is calculated as follows (computation rounds down):
```
CountOfClusters = DataSec / BPB_SecPerClus;
```

Sectors after the last whole cluster are not part of any cluster and are not used.

FAT type is determined by the number of clusters in the data area:
```
If(CountOfClusters < 4085) {
    /* Volume is FAT12 */
} else if(CountOfClusters < 65525) {
    /* Volume is FAT16 */
} else {
    /* Volume is FAT32 */
}
```

## Used sectors in Hst Imager

When optimizing an image to only used sectors, Hst Imager finds the free clusters of a FAT volume with `FatAllocationReader` (`Optimization/FileSystems/FatAllocationReader.cs`), using the calculations above:
- The reserved area, all FATs and the FAT12/FAT16 root directory are always used.
- A cluster is free only if its entry in the first FAT is 0. All other clusters are used, including bad and reserved clusters and clusters in chains that no directory entry points to (lost chains).
- Clusters the FAT has no entries for, and sectors after the last whole cluster, are treated as used.

Reading the FAT is preferred over walking the directory tree from the root directory. It is a single sequential read, and it does not drop allocated clusters that a directory walk would not reach, e.g. lost chains or clusters referenced from damaged directories.

## References

- Microsoft Extensible Firmware Initiative FAT32 File System Specification, FAT: General Overview of On-Disk Format, version 1.03.
