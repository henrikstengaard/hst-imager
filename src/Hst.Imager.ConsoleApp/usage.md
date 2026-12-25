# Usage

Hst Imager console app is invoked from the command line using the `hst.imager` command.

Invoking `hst.imager` command without any arguments, which will display available commands and options.  

Example of displaying usage:
```
hst.imager
```

The command line options for the Hst Imager console app are listed in the following sections.

# Administrator privileges

Commands accessing physical drives requires administrator privileges:
- Windows: Run `hst.imager` command from Command Prompt started as Administrator.
- macOS and Linux: Run `hst.imager` command from Terminal or shell with sudo, e.g. `sudo hst.imager list` to list physical drives.

Hst Imager will only allow access to removeable or USB attached physical drives.

## List physical drives

Lists physical drives. Requires administrator privileges.

Example of listing physical drives:
```
hst.imager list
```

## Display information about a physical drive or image file

Displays information about a physical drive or image file by reading Master Boot Record and Rigid Disk Block and displays a table with partition tables present. Physical drives requires administrator privileges.

Example of display information about a Windows physical drive:
```
hst.imager info \\.\PHYSICALDRIVE2
```

Example of display information about a Linux physical drive:
```
hst.imager info /dev/sdb
```

Example of display information about an 4GB vhd image file:
```
hst.imager info 4gb.vhd
```

## Read physical drive to image file

Reads physical drive to an image file. Requires administrator privileges. 

Example of displaying usage for reading a physical drive to an image file:
```
hst.imager read \\.\PHYSICALDRIVE2 4gb.vhd
```

Example of reading Windows physical drive to 4gb.vhd image file:
```
hst.imager read \\.\PHYSICALDRIVE2 4gb.vhd
```

Example of reading Linux physical drive to 4gb.vhd image file:
```
hst.imager read /dev/sdb 4gb.vhd
```

## Write image file to physical drive 

Writes an image file to physical drive. Requires administrator privileges.

Example of displaying usage for writing an image file to a physical drive:
```
hst.imager write
```

Example of writing 4GB vhd image file to Windows physical drive:
```
hst.imager write 4gb.vhd \\.\PHYSICALDRIVE2
```

Example of writing 4GB vhd image file to Linux physical drive:
```
hst.imager write 4gb.vhd /dev/sdb
```

## Compare physical drive and image file

Compares physical drive or image file and physical drive image file are identical. Physical drives requires administrator privileges.

Example of displaying usage for writing an image file to a physical drive:
```
hst.imager compare
```

Example of comparing 4GB vhd image file and Windows physical drive:
```
hst.imager compare 4gb.vhd \\.\PHYSICALDRIVE2
```

Example of comparing 4GB vhd image file and Linux physical drive:
```
hst.imager compare 4gb.vhd /dev/sdb
```

Example of comparing 4GB vhd image file and 4GB img image file:
```
hst.imager compare 4gb.vhd 4gb.img
```

## Transfer from one image file to another

Transfer an image file from one format to another.

Example of displaying usage for transfer:
```
hst.imager transfer
```

Example of transfer converting 4GB img image file to vhd image file:
```
hst.imager transfer 4gb.img 4gb.vhd
```

Example of transfer converting 4GB vhd image file to img image file:
```
hst.imager transfer 4gb.vhd 4gb.img
```

## Create a disk image file

Creates a disk image file with a defined size.

> **Note**
> The `blank` command is obsolete and will be removed in a future release. Use `create disk` instead.

Example of displaying usage for creating a disk image file:
```
hst.imager create disk
```

Example of creating a 4GB vhd disk image file:
```
hst.imager create disk 4gb.vhd 4gb
```

Example of creating a 4GB img disk image file:
```
hst.imager create disk 4gb.img 4gb
```

## Optimize image file size

Optimize image file size changes image file size to a either defined size or size of Rigid Disk Block. 

Example of displaying usage for optimizing image file size:
```
hst.imager optimize
```

Example of optimizing the size of a 16GB img image file to 4GB:
```
hst.imager optimize 16gb.img -s 4gb
```

Example of optimizing the size of a 16GB img image file to size of Rigid Disk Block:
```
hst.imager optimize 16gb.img -rdb
```

Compacting an image file copies only used sectors to a new sparse image file, which replaces the image file. Zero filled sectors are not written, so they don't use disk space. Img and hdf image files are created as sparse files (requires a file system supporting sparse files like NTFS, APFS or ext4) and vhd image files are created as dynamic vhd. Vhd image files are always compacted when optimized.

Example of compacting a 16GB img image file:
```
hst.imager optimize 16gb.img -c
```

Example of compacting a 4GB vhd image file:
```
hst.imager optimize 4gb.vhd
```

Option `--file-systems` (`-fs`) examines file systems to determine which sectors are used, so free sectors are not copied even if they contain data from deleted files. Supported file systems are FAT12, FAT16, FAT32, exFAT, OFS/FFS (DOS0-DOS7), PFS3 and SFS in Rigid Disk Block, Master Boot Record and Guid Partition Table partitions as well as partition hardfiles and floppy images without partition table. Sectors outside partitions and in partitions with unknown file systems are copied, if they are not zero filled.

Example of compacting a 4GB vhd image file only copying sectors used by file systems:
```
hst.imager optimize 4gb.vhd -fs
```

Example of compacting a 16GB img image file to size of Rigid Disk Block only copying sectors used by file systems:
```
hst.imager optimize 16gb.img -pt rdb -fs
```

## Read Master Boot Record information

Reads Master Boot Record from sector 0 and displays a table with partitions.

Example of displaying usage for reading Master Boot Record information:
```
hst.imager mbr info
```

Example of reading Master Boot Record information of a 4GB vhd image file:
```
hst.imager mbr info 4gb.vhd
```

## Initialize Master Boot Record

Initializes a new Master Boot Record. Existing Master Boot Record will be overwritten.

Example of displaying usage for initializing a new Master Boot Record:
```
hst.imager mbr init
```

Example of initializing Master Boot Record on a 4GB vhd image file:
```
hst.imager mbr init 4gb.vhd
```

## Add partition to Master Boot Record

Adds a partition to Master Boot Record with a defined size.

Automatically select next available start sector, if not defined

Example of displaying usage for adding a partition to Master Boot Record:
```
hst.imager mbr part add
```

Example of adding a FAT32 partition of 100MB to Master Boot Record on a 4GB vhd image file:
```
hst.imager mbr part add 4gb.vhd FAT32 100mb
```

Example of adding a FAT32 partition of remaining space to Master Boot Record on a 4GB vhd image file:
```
hst.imager mbr part add 4gb.vhd FAT32 *
```

## Delete partition from Master Boot Record

Deletes a partition from Master Boot Record.

Example of displaying usage for deleting a partition from Master Boot Record:
```
hst.imager mbr part del
```

Example of delete partition number 1 from Master Boot Record on a 4GB vhd image file:
```
hst.imager mbr part del 4gb.vhd 1
```

## Format partition in Master Boot Record

Formats a partition in Master Boot Record.

Example of displaying usage for formatting a partition in Master Boot Record:
```
hst.imager mbr part format
```

Example of formatting partition number 1 with label "PC" in Master Boot Record on a 4GB vhd image file:
```
hst.imager mbr part format 4gb.vhd 1 PC
```

Example of formatting partition number 1 with label "PC" in Master Boot Record on a 4GB vhd image file with exFAT file system and 64KB cluster size:
```
hst.imager mbr part format 4gb.vhd 1 PC --file-system exfat --cluster-size 64kb
```

Cluster size is only supported for FAT32 and exFAT file systems. If cluster size is not specified, optimal cluster size is calculated from partition size.

## Move partition in Master Boot Record or Guid Partition Table

Moves a primary partition in Master Boot Record or a partition in Guid Partition Table with FAT32, NTFS, exFAT or ext2/3/4 file system to a new start sector keeping its size. Partition data is copied to the new position and FAT32, NTFS, exFAT and ext2/3/4 file systems are updated with the new start sector. Ext file systems don't store their start sector. Partitions with other file systems can't be moved. The same command is available for Guid Partition Table as `gpt part move`.

**Backup important data before moving a partition. If moving is interrupted, e.g. by a power loss, data in the partition can be lost.**

Example of displaying usage for moving a partition in Master Boot Record:
```
hst.imager mbr part move
```

Example of moving partition number 1 to start at sector 4096 in Master Boot Record on a 4GB vhd image file:
```
hst.imager mbr part move 4gb.vhd 1 4096
```

Example of moving partition number 2 to start at sector 2097152 in Guid Partition Table on a 4GB vhd image file:
```
hst.imager gpt part move 4gb.vhd 2 2097152
```

## Resize partition in Master Boot Record or Guid Partition Table

Expands or shrinks a partition with FAT32, NTFS, exFAT or ext2/3/4 file system in Master Boot Record or Guid Partition Table including its file system. Files are kept and relocated, if they are in the area cut off when shrinking. Expanding a FAT32 file system beyond the size its file allocation table has room for expands the file allocation table, which renumbers all clusters without moving data. The same command is available for Guid Partition Table as `gpt part resize`.

**Backup important data before resizing a partition. If resizing is interrupted, e.g. by a power loss, data in the partition can be lost.**

The file system is checked for errors before it's resized. Use chkdsk or fsck.vfat to repair file systems with errors. Cluster size is kept, so a FAT32 file system must have at least 65525 clusters and at most 268435445 clusters after resizing.

An NTFS file system must be cleanly unmounted to be resized. Resizing is refused, if the NTFS file system is marked dirty, its log file has unwritten changes, or Windows is hibernated or uses Fast Startup. Shut down Windows completely with Fast Startup disabled, or run chkdsk /f, before resizing. An NTFS file system can have at most 4294967295 clusters, and compressed files at the end of the file system can't be relocated when shrinking. Volume shadow copies (restore points) become invalid when clusters are relocated.

An exFAT file system must be cleanly unmounted to be resized. Resizing is refused, if the exFAT file system is marked dirty. Run chkdsk /f or fsck.exfat before resizing. exFAT file systems with two file allocation tables (TexFAT) are not supported. Expanding an exFAT file system beyond the size its file allocation table has room for expands the file allocation table, which renumbers all clusters without moving data. Contiguous files with clusters relocated when shrinking get a cluster chain in the file allocation table, and lost clusters, which are allocated but not used by any file or directory, are freed.

An ext2, ext3 or ext4 file system must be cleanly unmounted to be resized. Resizing is refused, if the file system isn't clean, has errors, its journal needs recovery or it has orphan inodes. Run e2fsck in Linux before resizing. Ext file systems with meta_bg, bigalloc, inline_data, mmp, ea_inode, sparse_super2 or an external journal are not supported. Expanding adds block groups and is limited by the reserved group descriptor table blocks of the resize inode, and to 32-bit block numbers without the 64bit feature. Shrinking relocates blocks after the new end and inodes in removed block groups, which updates extent trees, block maps, extended attribute blocks and directory entries. If the last block group would be too small for its metadata, the file system is made smaller than the partition.

Size is rounded up to whole sectors and must fit in free space up to next partition or end of disk. Size `*` uses all of it up to the max size of the file system for its cluster size.

Example of displaying usage for resizing a partition in Master Boot Record:
```
hst.imager mbr part resize
```

Example of checking, if partition number 1 can be resized to 500MB without changing it in Master Boot Record on a 4GB vhd image file:
```
hst.imager mbr part resize 4gb.vhd 1 500mb --dry-run
```

Example of expanding partition number 1 to use all free space after it in Master Boot Record on a 4GB vhd image file:
```
hst.imager mbr part resize 4gb.vhd 1 *
```

Example of resizing partition number 2 to 1GB and moving it to start at sector 2097152 in Guid Partition Table on a 4GB vhd image file:
```
hst.imager gpt part resize 4gb.vhd 2 1gb --start-sector 2097152
```

## Calculate min size of partition in Master Boot Record or Guid Partition Table

Calculates the min size a partition with FAT32, NTFS, exFAT or ext2/3/4 file system in Master Boot Record or Guid Partition Table can be resized to without changing it. The file system is checked, which can take a while for large partitions. A partition resized to its min size has little or no free space left. The same command is available for Guid Partition Table as `gpt part min-size`.

Example of calculating min size of partition number 1 in Master Boot Record on a 4GB vhd image file:
```
hst.imager mbr part min-size 4gb.vhd 1
```

## Change volume name of partition in Master Boot Record or Guid Partition Table

Changes the volume name of a partition with FAT12/16/32, exFAT, NTFS or ext2/3/4 file system in Master Boot Record or Guid Partition Table without formatting it, so files are kept. The same command is available for Guid Partition Table as `gpt part label`.

Volume names can be up to 11 characters for FAT and exFAT, 32 characters for NTFS and 16 bytes for ext2/3/4. FAT volume names are changed to uppercase. The volume name is removed, if name is empty. NTFS and ext file systems must be cleanly unmounted.

Example of changing volume name of partition number 1 in Master Boot Record to "BOOT" on a 4GB vhd image file:
```
hst.imager mbr part label 4gb.vhd 1 BOOT
```

## Read Rigid Disk Block information

Reads Rigid Disk Block from sector 0-15 and displays a table with partitions.

Example of displaying usage for reading Rigid Disk Block information:
```
hst.imager rdb info
```

Example of reading Rigid Disk Block information from a 4GB vhd image file:
```
hst.imager rdb info 4gb.vhd
```

## Initialize Rigid Disk Block

Initializes a new Rigid Disk Block. Existing Rigid Disk Block will be overwritten.

Example of displaying usage for initializing Rigid Disk Block:
```
hst.imager rdb init
```

Example of initializing Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb init 4gb.vhd
```

Example of initializing Rigid Disk Block using cylinders, heads and sectors on a 4GB vhd image file:
```
hst.imager rdb init 4gb.vhd -chs 800,16,63
```

## Add file system to Rigid Disk Block

Adds a file system to Rigid Disk Block.

Example of displaying usage for adding file system to Rigid Disk Block:
```
hst.imager rdb fs add
```

Example of adding a file system with dos type PDS3 to Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb fs add 4gb.vhd pfs3aio PDS3
```

Example of adding Smart File System (SmartFilesystem from AmigaOS3.x\L in SFS.lha on aminet.net) with dos type SFS0 to Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb fs add 4gb.vhd SmartFilesystem SFS0
```

## Delete file system from Rigid Disk Block

Deletes a file system from Rigid Disk Block.

Example of displaying usage for deleting a file system from Rigid Disk Block:
```
hst.imager rdb fs del
```

Example of deleting file system number 1 from Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb fs del 4gb.vhd 1
```

## Export file system from Rigid Disk Block

Exports a file system from Rigid Disk Block.

Example of displaying usage for exporting a file system from Rigid Disk Block:
```
hst.imager rdb fs export
```

Example of exporting file system number 1 to file pfs3aio from Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb fs export 4gb.vhd 1 pfs3aio
```

## Import file systems to Rigid Disk Block

Imports file systems from physical drive, image file or Amiga Disk File (.adf) to Rigid Disk Block.

Example of displaying usage for importing file systems to Rigid Disk Block:
```
hst.imager rdb fs import
```

Example of importing file systems from a Windows physical drive to Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb fs import 4gb.vhd \\.\PHYSICALDRIVE2
```

Example of importing file systems from a 16GB vhd image file to Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb fs import 4gb.vhd 16gb.vhd
```

Example of importing FastFileSystem from Amiga OS 3.1 install disk .adf to Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb fs import 4gb.vhd amiga-os-310-install.adf DOS3 FastFileSystem
```

## Update file system in Rigid Disk Block

Updates a file system in Rigid Disk Block.

DOS Type updates will also update partitions using Dos type defined for file system.

Example of displaying usage for updating a file system in Rigid Disk Block:
```
hst.imager rdb fs update
```

Example of updating file system number 1 with dos type PFS3 in Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb fs update 4gb.vhd 1 --dos-type PFS3
```

## Add partition to Rigid Disk Block

Adds a partition to Rigid Disk Block with a defined size.

Automatically select next available start cylinder.

Example of displaying usage for add partition to Rigid Disk Block:
```
hst.imager rdb part add
```

Example of adding a bootable PDS3 partition of 100MB with device name DH0 to Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb part add 4gb.vhd DH0 PDS3 100mb --bootable
```

Example of adding a PDS3 partition of remaining space with device name DH0 to Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb part add 4gb.vhd DH0 PDS3 *
```

Example of adding a Smart File System SFS0 partition of remaining space with device name DH1 to Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb part add 4gb.vhd DH1 SFS0 *
```

## Delete partition from Rigid Disk Block

Deletes a partition from Rigid Disk Block.

Example of displaying usage for deleting a partition from Rigid Disk Block:
```
hst.imager rdb part del
```

Example of delete partition number 1 from Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb part del 4gb.vhd 1
```

## Export partition from Rigid Disk Block

Exports a partition from Rigid Disk Block to a hard file .hdf.

Example of displaying usage for exporting a partition from Rigid Disk Block:
```
hst.imager rdb part export
```

Example of exporting partition number 1 to dh0.hdf hard file from Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb part export 4gb.vhd 1 dh0.hdf
```

## Format partition in Rigid Disk Block

Formats a partition in Rigid Disk Block.

Example of displaying usage for formatting a partition in Rigid Disk Block:
```
hst.imager rdb part format
```

Example of formatting partition number 1 with volume name "Workbench" in Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb part format 4gb.vhd 1 Workbench
```

Partitions with dos types DOS0-DOS7 (OFS/FFS), PFS3/PDS3 (PFS3) and SFS0 (Smart File System) can be formatted. SFS2 (Smart File System with large file support) is not supported.

## Import partition to Rigid Disk Block

Imports a partition to Rigid Disk Block from a hard file .hdf.

**Imported partition will use heads and sectors as defined in the Rigid Disk Block. If the imported partition uses different heads or sectors, the contents of partition will not work properly.**

Example of displaying usage for importing a partition to Rigid Disk Block:
```
hst.imager rdb part import
```

Example of importing partition from dh0.hdf hard file with dos type PDS3 and device name DH0 to Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb part import dh0.hdf 4gb.vhd PDS3 DH0
```

## Kill partition in Rigid Disk Block

Kills and restores a partition in Rigid Disk Block. Inspired by killpart from Thomas Rapp on EAB forum http://eab.abime.net/showthread.php?t=69128.

A killed partition will appear as unformatted in Amiga OS.

When killing a partition, current boot bytes are displaying, which can be used to restore partition.

Example of displaying usage for killing a partition in Rigid Disk Block:
```
hst.imager rdb part kill
```

Example of killing partition number 1 with boot bytes hex values 00000000 in Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb part kill 4gb.vhd 1 00000000
```

Example of restoring partition number 1 with PFS3 boot bytes hex values 50465301 in Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb part kill 4gb.vhd 1 50465301
```

## Move partition in Rigid Disk Block

Moves a partition in Rigid Disk Block to a new start cylinder keeping its size.

**Backup important data before moving a partition. If moving is interrupted, e.g. by a power loss, data in the partition can be lost.**

Partitions formatted with DOS0-DOS7 (OFS/FFS), PFS3/PDS3 (PFS3) and SFS0 (Smart File System) are checked for errors before they are moved. Use recovery command to repair file systems with errors. Other partitions are moved by only copying their data.

Example of displaying usage for moving a partition in Rigid Disk Block:
```
hst.imager rdb part move
```

Example of moving partition number 2 to start at cylinder 500 in Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb part move 4gb.vhd 2 500
```

## Resize partition in Rigid Disk Block

Expands or shrinks a partition in Rigid Disk Block including its file system. Files are kept and moved, if they are in the area cut off when shrinking.

**Backup important data before resizing a partition. If resizing is interrupted, e.g. by a power loss, data in the partition can be lost.**

Partitions must be formatted with DOS0-DOS7 (OFS/FFS), PFS3/PDS3 (PFS3) or SFS0 (Smart File System). The file system is checked for errors before it's resized. Use recovery command to repair file systems with errors. Shrinking a PFS3 partition can remove deleted files, which could otherwise be undeleted.

Size is rounded up to whole cylinders and must fit in free space up to next partition or end of Rigid Disk Block. Size `*` uses all of it. Use `rdb resize` command first, if the Rigid Disk Block is smaller than the disk.

Example of displaying usage for resizing a partition in Rigid Disk Block:
```
hst.imager rdb part resize
```

Example of checking, if partition number 2 can be resized to 500MB without changing it in Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb part resize 4gb.vhd 2 500mb --dry-run
```

Example of resizing partition number 2 to 500MB in Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb part resize 4gb.vhd 2 500mb
```

Example of expanding partition number 2 to use all free space after it in Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb part resize 4gb.vhd 2 *
```

Example of resizing partition number 2 to 1GB and moving it to start at cylinder 500 in Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb part resize 4gb.vhd 2 1gb --start-cylinder 500
```

## Calculate min size of partition in Rigid Disk Block

Calculates the min size a partition in Rigid Disk Block can be resized to without changing it. It supports the same file systems as resizing a partition and checks the file system, which can take a while for large partitions.

The min size depends on the files in the partition. PFS3 partitions have a reserved area, which can't be shrunk, so the min size can be much larger than the files in it. A partition resized to its min size has little or no free space left.

Example of displaying usage for calculating min size of a partition in Rigid Disk Block:
```
hst.imager rdb part min-size
```

Example of calculating min size of partition number 2 in Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb part min-size 4gb.vhd 2
```

## Change volume name of partition in Rigid Disk Block

Changes the volume name of a partition in Rigid Disk Block without formatting it, so files are kept. Partitions with DOS type DOS0-7, PFS3, PDS3 and SFS0 are supported. Volume names can be up to 30 characters and can't contain ':' or '/'.

Example of displaying usage for changing volume name of a partition in Rigid Disk Block:
```
hst.imager rdb part label
```

Example of changing volume name of partition number 2 in Rigid Disk Block to "Games" on a 4GB vhd image file:
```
hst.imager rdb part label 4gb.vhd 2 Games
```

## Update partition in Rigid Disk Block

Updates a partition in Rigid Disk Block.

Example of displaying usage for updating a partition in Rigid Disk Block:
```
hst.imager rdb part update
```

Example of updating partition number 1 setting it bootable in Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb part update 4gb.vhd 1 --bootable true
```

Example of updating partition number 1 setting max transfer to 130560 in Rigid Disk Block on a 4GB vhd image file:
```
hst.imager rdb part update 4gb.vhd 1 --max-transfer 130560
```

## Recovery

Recovery commands scan and repair partition tables, Amiga file systems and FAT32, NTFS, exFAT and ext2/3/4 file systems and salvage directories and files from damaged file systems.

Supported partition tables and file systems:
- Rigid Disk Block (RDB), also in PiStorm RDB partitions: scan and repair. Repair fixes checksums, block pointers and partitions using file systems found on disk or rebuilds the Rigid Disk Block from file systems found on disk.
- Guid Partition Table (GPT): scan and repair. Repair restores primary header and partition entries from backup or backup from primary.
- Master Boot Record (MBR): scan only.
- Fast File System (DOS\0-DOS\7), Professional File System (PFS\3, PDS\3) and Smart File System (SFS\0): scan, repair and salvage. Fast File System in .adf files is also supported.
- FAT32 in Master Boot Record and Guid Partition Table partitions: scan, repair and salvage. Repair restores boot sector from backup boot sector, fixes file allocation tables, invalid and cross-linked cluster chains, file sizes, directory entries and free cluster count and saves lost cluster chains as files `FILEnnnn.CHK` in a `FOUND.nnn` directory in the root directory.
- NTFS in Master Boot Record and Guid Partition Table partitions: scan, repair and salvage. Scan checks boot sector and backup boot sector, MFT mirror, MFT records, clusters used by files, MFT bitmap, cluster bitmap and directory indexes. Repair is limited and only restores boot sector from backup boot sector or backup boot sector from boot sector, restores damaged system MFT records from MFT mirror or MFT mirror from MFT and fixes MFT bitmap and cluster bitmap. Damaged MFT records, cross-linked clusters and directory indexes are reported, but not repaired. When repair writes changes, the log file is reset and the volume is marked dirty, so Windows runs chkdsk to complete the repair, when the disk is mounted next time. Repair isn't possible, if Windows is hibernated or Fast Startup is enabled. Salvage reads directories from MFT records instead of directory indexes, so files are salvaged even if directory indexes are damaged. Compressed and sparse files are salvaged, while encrypted files, reparse points (e.g. symbolic links) and alternate data streams are skipped.
- exFAT in Master Boot Record and Guid Partition Table partitions: scan, repair and salvage. Scan checks main and backup boot regions, file allocation table, allocation bitmap, up-case table, directory entry sets with set checksums and name hashes, cluster chains and contiguous clusters used by files and directories and percent in use. Repair restores main boot region from backup boot region or backup boot region from main boot region, fixes directory entry sets, invalid and cross-linked cluster chains, data lengths, the allocation bitmap and percent in use, writes the recommended up-case table, if it's damaged, and clears the volume dirty flag. Lost clusters, which are allocated in the allocation bitmap, but not used by any file or directory, are freed. exFAT file systems with two file allocation tables (TexFAT) can be scanned and salvaged, but not repaired.
- ext2, ext3 and ext4 in Master Boot Record and Guid Partition Table partitions: scan, repair and salvage. Scan checks superblock and group descriptors, inodes, extent trees and block maps, extended attribute blocks, journal and orphan inodes, directories including hashed directory indexes, directory connectivity, link counts, block and inode bitmaps and free counts including metadata checksums. Repair restores superblock and group descriptors from backups, fixes checksums, invalid inodes, extent tree and block map entries, inode sizes and block counts, directory entries, link counts, bitmaps and free counts, clears invalid hashed directory indexes and orphan lists and connects unattached files and directories to `lost+found` as `#inode`. Blocks used by more than one inode are reported, but not repaired. Journal isn't replayed, so repair isn't done, if journal needs recovery: mount the file system in Linux or run e2fsck to recover journal first. Salvage reads directories and files from inodes, also from file systems with inline data, and skips symbolic links, devices, fifos and sockets. File systems with bigalloc, meta_bg or sparse_super2 feature aren't supported.

A detailed log is written for each recovery command. The log is written next to the image file or in the home directory for physical drives, unless a path is set with `--recovery-log`.

Repair writes changes to the disk and can potentially corrupt the partition table or file system further. Repair should only be done on a backup of the disk or image file. Repair commands show a warning and ask to confirm the repair. Use `--yes` to confirm repair without asking, e.g. in scripts.

Scan commands exit with exit code 2, if errors are found.

Example of displaying usage for recovery:
```
hst.imager recovery
```

### Scan partition table

Scans partition tables for errors without writing any changes. Partition tables present are detected, unless type is set with `--type` or path contains partition table, e.g. `4gb.vhd\rdb`.

Example of scanning partition tables on a 4GB vhd image file:
```
hst.imager recovery partitiontable scan 4gb.vhd
```

Example of scanning Rigid Disk Block on a 4GB vhd image file writing log to scan.log:
```
hst.imager recovery pt scan 4gb.vhd\rdb --recovery-log scan.log
```

### Repair partition table

Repairs partition tables. Rigid Disk Block repair mode can be set with `--mode`:
- Auto: Fix Rigid Disk Block, if found. Otherwise rebuild Rigid Disk Block (default).
- Fix: Fix existing Rigid Disk Block by repairing checksums, block pointers and partitions using file systems found on disk.
- Rebuild: Rebuild new Rigid Disk Block from disk size and file systems found on disk.

Example of repairing Rigid Disk Block on a 4GB vhd image file:
```
hst.imager recovery pt repair 4gb.vhd --type rdb
```

Example of rebuilding Rigid Disk Block on a 4GB vhd image file without asking to confirm repair:
```
hst.imager recovery pt repair 4gb.vhd\rdb --mode rebuild --yes
```

### Full scan

Scans partition tables and file systems in all Rigid Disk Block partitions with supported file systems and FAT32, NTFS, exFAT and ext2/3/4 file systems in Master Boot Record and Guid Partition Table partitions without writing any changes. Full scan of a disk includes PiStorm Rigid Disk Blocks in Master Boot Record and Guid Partition Table partitions. Partition table and file system scans are written to the same log file.

Example of full scan of partition tables and file systems on a 4GB vhd image file:
```
hst.imager recovery scan 4gb.vhd
```

Example of full scan of Rigid Disk Block and file systems in its partitions on a 4GB vhd image file:
```
hst.imager recovery scan 4gb.vhd\rdb
```

### Full repair

Repairs partition tables, reads partitions again and repairs file systems in all Rigid Disk Block partitions with supported file systems and FAT32, NTFS, exFAT and ext2/3/4 file systems in Master Boot Record and Guid Partition Table partitions. Full repair of a disk includes PiStorm Rigid Disk Blocks in Master Boot Record and Guid Partition Table partitions. Partition table and file system repairs are written to the same log file. Rigid Disk Block repair mode can be set with `--mode` like repair partition table.

Example of full repair of partition tables and file systems on a 4GB vhd image file:
```
hst.imager recovery repair 4gb.vhd
```

Example of full repair of Rigid Disk Block and file systems in its partitions on a 4GB vhd image file without asking to confirm repair:
```
hst.imager recovery repair 4gb.vhd\rdb --yes
```

### Scan file system

Scans file system in a Rigid Disk Block partition, .adf file or FAT32, NTFS, exFAT or ext2/3/4 file system in a Master Boot Record or Guid Partition Table partition for errors without writing any changes. Rigid Disk Block partition is selected by device name or partition number, Master Boot Record and Guid Partition Table partitions by partition number.

Example of scanning file system in partition DH0 in Rigid Disk Block on a 4GB vhd image file:
```
hst.imager recovery fs scan 4gb.vhd\rdb\dh0
```

Example of scanning file system in a .adf file:
```
hst.imager recovery fs scan workbench.adf
```

Example of scanning FAT32 file system in Master Boot Record partition number 1 on a 4GB image file:
```
hst.imager recovery fs scan 4gb.img\mbr\1
```

### Repair file system

Repairs file system in a Rigid Disk Block partition, .adf file or FAT32, NTFS, exFAT or ext2/3/4 file system in a Master Boot Record or Guid Partition Table partition. NTFS repair is limited, see supported file systems above, and chkdsk should be run in Windows afterwards.

Example of repairing file system in partition number 1 in Rigid Disk Block on a 4GB vhd image file:
```
hst.imager recovery fs repair 4gb.vhd\rdb\1
```

Example of repairing FAT32 file system in Guid Partition Table partition number 2 on a 4GB image file:
```
hst.imager recovery fs repair 4gb.img\gpt\2
```

Example of repairing NTFS file system in Master Boot Record partition number 1 on a 4GB image file:
```
hst.imager recovery fs repair 4gb.img\mbr\1
```

Example of repairing exFAT file system in Guid Partition Table partition number 1 on a 4GB image file:
```
hst.imager recovery fs repair 4gb.img\gpt\1
```

Example of repairing ext4 file system in Master Boot Record partition number 2 on a 4GB image file:
```
hst.imager recovery fs repair 4gb.img\mbr\2
```

### Salvage file system

Salvages directories and files from file system in a Rigid Disk Block partition, .adf file or FAT32, NTFS, exFAT or ext2/3/4 file system in a Master Boot Record or Guid Partition Table partition to a directory. The file system is never written to, so salvage can be used on damaged file systems, which can't be repaired. Amiga names, protection bits and comments are written as UAE metadata, UAEFSDB (supported by WinUAE, FS-UAE and Amiberry) or UAE metafiles (supported by FS-UAE) with `--uaemetadata`. `Auto` (default) uses the type already used in the output directory or UAEFSDB, if none is used. Directories and files from FAT32, NTFS, exFAT and ext2/3/4 file systems are written as plain directories and files with their long names and `--uaemetadata` is not used. Directories and files, which can't be reached from root directory, are salvaged to a lost directory, unless `--no-orphans` is set.

Example of salvaging directories and files from partition DH0 in Rigid Disk Block on a 4GB vhd image file to directory salvaged:
```
hst.imager recovery fs salvage 4gb.vhd\rdb\dh0 salvaged
```

Example of salvaging directories and files from partition DH0 in Rigid Disk Block on a 4GB vhd image file to directory salvaged with UAE metafiles:
```
hst.imager recovery fs salvage 4gb.vhd\rdb\dh0 salvaged --uaemetadata UaeMetafile
```

Example of salvaging directories and files from FAT32 file system in Master Boot Record partition number 1 on a 4GB image file to directory salvaged:
```
hst.imager recovery fs salvage 4gb.img\mbr\1 salvaged
```
