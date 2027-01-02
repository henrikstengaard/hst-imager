# Release notes

## v2.3

Hst Imager console:
- Add fs date command to set date of directories and files in Amiga, FAT, exFAT and NTFS file systems and local directories.
- Add fs comment command to set or remove comment of directories and files in Amiga file systems and in UAE metadata for local directories.
- Add fs mklink command to create links to directories and files in Amiga file systems.
- Fix directories and files in subdirectories of exFAT file systems being created in root directory on macOS and Linux.

## v2.2

Hst Imager Gui:
- Add changing volume name of existing partitions without formatting them to partition page for FAT12/16/32, exFAT, NTFS and ext2/3/4 file systems in Master Boot Record and Guid Partition Table and DOS\0-7, PFS3 and SFS0 file systems in Rigid Disk Block.
- Add changing file system of existing Rigid Disk Block partitions to partition page, when they are formatted.
- Fix optimize replacing image file and opening image files failing, when other processes like antivirus or search indexers have them open.

Hst Imager console:
- Add mbr part label, gpt part label and rdb part label commands to change volume name of a partition without formatting it.
- Fix optimize replacing image file and opening image files failing, when other processes like antivirus or search indexers have them open.
- Fix log messages and progress being written multiple times, when running scripts with multiple commands.
- Fix sizes with tb unit not being accepted.
- Improve speed of fs copy command to PFS3 partitions with many files, most noticeable for directories with many files.
- Update Hst.Amiga to v1.0.300, Hst.Core and hst.compression to v1.0.105.

## v2.1

Hst Imager Gui:
- Add compact and examine file systems options to optimize page.
- Show original file size, optimized or compacted file size and percent reduced when optimize completes.
- Change size units in blank, format, optimize and media selection to binary units (1 GB = 1024 MB) like console app and sizes displayed.
- Show bytes processed and elapsed time without total size and ETA when writing, converting or comparing gzip compressed images, as uncompressed size is unknown.
- Add Smart File System (SFS0) to format page with option to download SmartFilesystem from aminet.net.
- Add formatting Smart File System (SFS0) partitions in Rigid Disk Block in partition page with option to download SmartFilesystem from aminet.net.
- Add recovery page for scanning and repairing partition tables (RDB, GPT and MBR scan) and Amiga file systems (FFS, PFS3 and SFS) and salvaging directories and files from Amiga file systems to a directory with UAE metadata. A detailed log is written next to the image file or in the home directory for physical disks.
- Add collapsable details panel to progress showing recovery log messages appended while recovery is running and after it completes.
- Add full repair to recovery page repairing partition tables and file systems in Rigid Disk Block partitions including PiStorm Rigid Disk Blocks.
- Select action (scan, repair or salvage) and target (disk, partition tables or file system) in recovery page, followed by partition table or partition. Disk target scans or repairs partition tables and file systems in all Rigid Disk Block partitions.
- Read disk again after repairing in recovery page, so repaired partition tables and partitions can be selected.
- Add partitions in PiStorm Rigid Disk Blocks to targets for scanning, repairing and salvaging file systems in recovery page.
- Add resizing existing Rigid Disk Block partitions including their file system (DOS\0-7, PFS3 and SFS0) to partition page. Min size is calculated, when a partition is edited or shrunk, and partition dialog has buttons to use min, max and original size.
- Add moving existing Rigid Disk Block partitions to partition page by dragging them or using cut and paste. New and existing partitions can be moved over other partitions, if there's room for them on the other side.
- Add moving and resizing existing Master Boot Record and Guid Partition Table partitions with FAT32 file system to partition page.
- Add moving and resizing existing Master Boot Record and Guid Partition Table partitions with NTFS file system to partition page.
- Add moving and resizing existing Master Boot Record and Guid Partition Table partitions with exFAT file system to partition page.
- Add moving and resizing existing Master Boot Record and Guid Partition Table partitions with ext2, ext3 and ext4 file systems to partition page.
- Fix FAT32 format writing volume label in boot sector padded with zeros instead of spaces, which made fsck.vfat report boot sector and root directory labels as different.
- Add scanning, repairing and salvaging FAT32 file systems in Master Boot Record and Guid Partition Table partitions to recovery page. Full scan and full repair of a disk also scans and repairs FAT32 file systems. FAT32 file systems are salvaged as plain directories and files with long names.
- Add scanning, repairing and salvaging NTFS file systems in Master Boot Record and Guid Partition Table partitions to recovery page. NTFS repair is limited to boot sectors, MFT mirror, MFT bitmap and cluster bitmap and marks the file system dirty, so Windows runs chkdsk at next mount. Full scan and full repair of a disk also scans and repairs NTFS file systems.
- Add scanning, repairing and salvaging exFAT file systems in Master Boot Record and Guid Partition Table partitions to recovery page. Lost clusters are freed by repair and exFAT file systems with two file allocation tables (TexFAT) can only be scanned and salvaged. Full scan and full repair of a disk also scans and repairs exFAT file systems. exFAT file systems are salvaged as plain directories and files with long names.
- Add scanning, repairing and salvaging ext2, ext3 and ext4 file systems in Master Boot Record and Guid Partition Table partitions to recovery page. Repair isn't done, if journal needs recovery, and blocks used by more than one inode are reported, but not repaired. Full scan and full repair of a disk also scans and repairs ext2, ext3 and ext4 file systems. ext2, ext3 and ext4 file systems are salvaged as plain directories and files.
- Rename blank page to create page.
- Add Auto UAE metadata to salvage in recovery page, which is the new default, using the type already used in the output directory or UAEFSDB, if none is used.

Hst Imager console:
- Add create disk command to create a disk image file, which replaces blank command. Blank command is obsolete, logs a warning and will be removed in a future release.
- Add original file size, optimized or compacted file size and percent reduced to optimize command output.
- Add compact option to optimize command copying only used sectors to a new sparse image file (sparse img/hdf or dynamic vhd), which replaces the image file. Zero filled sectors are not written. Vhd image files are always compacted when optimized.
- Add file systems option to optimize command examining FAT12/16/32, exFAT, OFS/FFS (DOS\0-7), PFS3 and SFS file systems in Rigid Disk Block, Master Boot Record and Guid Partition Table partitions, so free sectors are not copied when compacting.
- Read uncompressed size of xz compressed images from xz indexes instead of decompressing entire image when opening it.
- Gzip compressed images are no longer decompressed to determine uncompressed size when opening them. Size is unknown and data is processed until end of image, so progress shows bytes processed and elapsed time only. Converting to vhd decompresses the gzip compressed image once to determine the vhd size.
- Add Smart File System (SFS0) support for reading and writing files with fs commands and formatting with rdb part format and format commands. SFS2 (large file support) is not supported.
- Format command asks to download SmartFilesystem from aminet.net, if file system path is not set for SFS0.
- File systems in amiga hunk format (68k) are preferred when finding file systems in media containing file systems for multiple platforms, e.g. SFS.lha with SmartFilesystem for AmigaOS 3.x and AmigaOS 4.
- Add recovery command with partition table scan and repair (RDB, GPT and MBR scan) and file system scan, repair and salvage (FFS, PFS3 and SFS) sub commands. A detailed log is written next to the image file or in the home directory for physical drives. Repair asks to confirm repair, unless --yes is set. Salvage writes UAEFSDB or UAE metafiles.
- Add recovery repair command for full repair of partition tables and file systems in Rigid Disk Block partitions including PiStorm Rigid Disk Blocks.
- Add recovery scan command for full scan of partition tables and file systems in Rigid Disk Block partitions including PiStorm Rigid Disk Blocks.
- Add rdb part resize command to expand or shrink a partition in Rigid Disk Block including its file system (DOS\0-7, PFS3 and SFS0).
- Add rdb part min-size command to calculate the min size a partition in Rigid Disk Block can be resized to.
- Add mbr part move and gpt part move commands to move a partition with FAT32 file system in Master Boot Record or Guid Partition Table, updating FAT32 file system with new start sector.
- Add mbr part resize and gpt part resize commands to expand or shrink a partition in Master Boot Record or Guid Partition Table including its FAT32 file system.
- Add mbr part min-size and gpt part min-size commands to calculate the min size a partition with FAT32 file system can be resized to.
- Add NTFS file system support to mbr part move, gpt part move, mbr part resize, gpt part resize, mbr part min-size and gpt part min-size commands. Shrinking relocates clusters after the new end and updates MFT records. NTFS file systems, which are dirty, hibernated or have an unclean log file, are not resized.
- Add exFAT file system support to mbr part move, gpt part move, mbr part resize, gpt part resize, mbr part min-size and gpt part min-size commands. Shrinking relocates clusters after the new end, and expanding beyond the size the file allocation table has room for expands it. exFAT file systems, which are dirty, are not resized.
- Add ext2, ext3 and ext4 file system support to mbr part move, gpt part move, mbr part resize, gpt part resize, mbr part min-size and gpt part min-size commands. Shrinking relocates blocks and inodes after the new end, and expanding adds block groups using reserved group descriptor table blocks. Ext file systems, which are not cleanly unmounted or need journal recovery, are not resized.
- Fix rdb part move command moving wrong data, when partition starts or is moved beyond 4GB.
- Fix rdb part move command not updating position stored in Smart File System (SFS0). Partitions with a damaged DOS\0-7, PFS3 or SFS0 file system must be repaired before they can be moved.
- Fix cancelling rdb part move command damaging data, when a partition not formatted or with another file system is moved to a position overlapping its current position.
- Fix fs copy and move commands failing, when source and destination are different Rigid Disk Block partitions in the same image file or physical drive.
- Update Hst.Amiga to v1.0.297, Hst.Core and hst.compression to v1.0.104.
- Fix FAT32 format writing volume label in boot sector padded with zeros instead of spaces, which made fsck.vfat report boot sector and root directory labels as different.
- Add scanning, repairing and salvaging FAT32 file systems in Master Boot Record and Guid Partition Table partitions to recovery fs commands, e.g. disk.img\mbr\1. Repair restores boot sector from backup boot sector, fixes file allocation tables, invalid and cross-linked cluster chains, file sizes, directory entries and free cluster count and saves lost cluster chains as files in a FOUND.nnn directory. Full scan and full repair also scan and repair FAT32 file systems in Master Boot Record and Guid Partition Table partitions.
- Add scanning, repairing and salvaging NTFS file systems in Master Boot Record and Guid Partition Table partitions to recovery fs commands. Scan checks boot sectors, MFT mirror, MFT records, clusters used by files, MFT bitmap, cluster bitmap and directory indexes. Repair restores boot sector or backup boot sector, MFT records from MFT mirror or MFT mirror and fixes MFT bitmap and cluster bitmap, resets log file and marks the file system dirty, so Windows runs chkdsk at next mount. Salvage reads directories from MFT records, so files are salvaged even if directory indexes are damaged, and supports compressed and sparse files. Full scan and full repair also scan and repair NTFS file systems.
- Add scanning, repairing and salvaging exFAT file systems in Master Boot Record and Guid Partition Table partitions to recovery fs commands. Scan checks main and backup boot regions, file allocation table, allocation bitmap, up-case table, directory entry sets, cluster chains and percent in use. Repair restores boot regions, fixes directory entry set checksums and name hashes, invalid and cross-linked cluster chains, data lengths, allocation bitmap and percent in use, writes recommended up-case table, if damaged, frees lost clusters and clears volume dirty flag. Salvage reads directory entry sets leniently and salvages lost directories and clusters to a lost directory. Full scan and full repair also scan and repair exFAT file systems.
- Add scanning, repairing and salvaging ext2, ext3 and ext4 file systems in Master Boot Record and Guid Partition Table partitions to recovery fs commands. Scan checks superblock, group descriptors, inodes, extent trees, block maps, directories, connectivity, link counts, bitmaps and metadata checksums. Repair restores superblock and group descriptors from backups, fixes checksums, inodes, directory entries, link counts, bitmaps and free counts and connects unattached files and directories to lost+found. Journal isn't replayed, so repair isn't done, if journal needs recovery. Recovery scan and recovery repair commands also scan and repair ext2, ext3 and ext4 file systems.
- Fix fs copy, move, delete and other fs commands not updating free cluster count in FAT32 file system info sector, which made fsck.vfat report free cluster summary wrong.
- Fix read, write, convert, compare and rdb part move commands rarely failing after copying all data with an error, that bytes processed is not equal to size, when a progress update was delayed.
- Add Auto UAE metadata to fs dir command, which is the new default. Auto detects and reads both UAEFSDB and UAE metafiles in local directories, using UAEFSDB, if a file has both. Amiga protection bits are shown as attributes, when UAE metadata is detected.
- Add Auto UAE metadata to fs copy command, which is the new default. Auto reads both UAEFSDB and UAE metafiles from local directories and writes the type already used in each local destination directory, UAEFSDB if none is used. New directories use the same type as their parent directory.
- Add Auto UAE metadata to fs move, fs extract and recovery fs salvage commands, which is the new default. Move and extract write the type already used in each local destination directory, UAEFSDB if none is used. Salvage writes the type already used in the output directory, UAEFSDB if none is used.
- Add Auto UAE metadata to fs attrib command setting Amiga protection bits, if local directory already has UAE metadata, and writing the type already used. Default for fs attrib is still None.

## v1.0

Hst Imager Gui:
- Update overview and details displayed when selecting image file or physical drive in compare, convert, info, optimize, read and write pages:
  - Reads GPT, MBR and RDB partition tables.
  - Better overview of partition tables, partitions and unallocated parts.
- Add force option, number of retries and size option to read, write and compare pages.
- Add size option to optimize page.
- Fix physical drive selection in compare, info, read and write pages to auto select first physical drive, if available.
- Fix Windows querying physical drives by replacing wmic with kernel32.dll for more accurate disk size and faster querying.
- Fix Windows raw disk access locking drives properly before reading or writing.
- Fix Windows raw disk access ignoring/skipping physical drives reporting "not ready error", which occurs with some USB card readers.

Hst Imager console:
- Add file system commands supporting local directories, image files and physical drives:
  - Dir command: List files in local directories, image files, physical drives, .zip, .lha, .adf and .iso files.
  - Copy command: Copy files between local directories, image files and physical drives supporting file systems FAT32, EXT2-4, Fast File System (DOS\0-7) and Professional File System (PFS\3 and PDS\3).
  - Extract command: Extract files from .zip, .lha, .lzx, .adf and .iso to local directories, image files and physical drives.