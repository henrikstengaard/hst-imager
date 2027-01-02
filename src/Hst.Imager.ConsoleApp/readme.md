# Hst Imager Console

[<img src="../../assets/hst-imager-console.png" width="75%" alt="Hst Imager Console" />](../../assets/hst-imager-console.png)

Console version of Hst Imager to read and write disk images to and from physical drives.

This tool can be used to create new disk images or create images of physical drives like hard disks, SSD, CF- and MicroSD-cards for backup and/or modification and then write them to physical drives.

> **Warning**
> Hst Imager has been tested extensively regarding it's raw disk access.
> However it's highly recommended to make a backup of your physical drive or image file, so your working with a copy in case Hst Imager might corrupt it.
> **YOU HAVE BEEN WARNED NOW!**

> **Warning**
> Hst Imager filters out fixed disks, so only USB attached physical drives are accessible. Be very sure to select the correct physical drive. Otherwise Hst Imager might destroy your disk and it's file system.
> Raw disk access requires administrator privileges, so you need to run as administrator or with sudo.

## Features

Hst Imager console comes with following features:
- List physical drives.
- Read information from physical drive or image file listing partitions, types, file systems and offsets.
- Read disk to image file.
- Write image file to physical drive.
- Compare physical drive and image file.
- Transfer from one image file to another. This includes converting, importing and exporting from one image file to another and between .img/.hdf and .vhd (supports reading from .rar, .zip, .gz, .xz compressed image files).
- Create .img/.hdf and .vhd disk image file.
- Optimize image file size.
- Format physical drive or image file with Master Boot Record, Guid Partition Table or Rigid Disk Block partition table, add partitions and format them.
- File system:
  - Supports local files and directories, image files, physical drives, ISO9660 .iso, Zip archive .zip, Lha archive .lha or Amiga Disk File .adf as source.
  - Supports local files and directories, image files, physical drives or Amiga Disk File .adf as destination.
  - List directories and files in a file system.
  - Copy directories and files from source to destination file system.
  - Move directories and files from source to destination file system.
  - Extract directories and files from source to destination file system.
  - Create a directory in a file system.
  - Set attributes or protection bits of directories and files in a file system.
  - Set date of directories and files in a file system.
  - Set comment of directories and files in an Amiga file system.
  - Create links to directories and files in an Amiga file system.
- Amiga Disk File:
  - Create ADF disk image file.
- Master Boot Record:
  - Read Master Boot Record information.
  - Initialize Master Boot Record.
  - Add partition to Master Boot Record.
  - Delete partition from Master Boot Record.
  - Export partition from Master Boot Record to file.
  - Format partition in Master Boot Record.
  - Import partition from file to Master Boot Record partition.
  - Clone partition from Master Boot Record to same or other Master Boot Record partition.
- Guid Partition Table:
  - Read Guid Partition Table information.
  - Initialize Guid Partition Table.
  - Add partition to Guid Partition Table.
  - Delete partition from Guid Partition Table.
  - Format partition in Guid Partition Table.
- Rigid Disk Block:
  - Read Rigid Disk Block information.
  - Initialize Rigid Disk Block.
  - Resize Rigid Disk Block.
  - Add file system to Rigid Disk Block.
  - Delete file system from Rigid Disk Block.
  - Export file system from Rigid Disk Block to file.
  - Import file system from Rigid Disk Block, PiStorm RDB, .iso, .lha or .adf file.
  - Update file system in Rigid Disk Block.
  - Add partition to Rigid Disk Block.
  - Copy partition from one Rigid Disk Block to another.
  - Delete partition from Rigid Disk Block.
  - Export partition from Rigid Disk Block to hard file.
  - Format partition in Rigid Disk Block.
  - Import partition from hard file to Rigid Disk Block.
  - Kill and restore partition in Rigid Disk Block.
  - Move partition in Rigid Disk Block.
  - Update partition in Rigid Disk Block.
  - Backup Rigid Disk Block to file.
  - Restore Rigid Disk Block from file. 

## Supported operating systems

Hst Imager supports following operating systems:
- Windows
- macOS
- Linux

## Installation

To install Hst Imager console, here's an overview of operating systems, architecture and which asset to download and install:
| Operating System | Architecture | Asset |
|---|---|---|
| Windows | 64-bit | hst-imager_console_windows_x64.zip |
| Windows | ARM 64-bit | hst-imager_console_windows_arm64.zip |
| Windows | 32-bit | hst-imager_console_windows_x86.zip |
| MacOS | M1+ 64-bit | hst-imager_console_macos_arm64.zip |
| MacOS | Intel 64-bit | hst-imager_console_macos_x64.zip |
| Linux | 64-bit | hst-imager_console_linux_x64.zip |
| Linux | ARM 64-bit | hst-imager_console_linux_arm64.zip |
| Linux | ARM 32-bit | hst-imager_console_linux_arm.zip |

Hst Imager console can be installed with following steps:
1. Download latest Hst Imager console version from [releases](https://github.com/henrikstengaard/hst-imager/releases).
2. Extract Hst Imager console zip file.

Hst Imager is now ready to use.

**MacOS installation requires codesign as described in next section!**

### MacOS codesign

Hst Imager console is not signed with an Apple developer certificate and will not run unless it's signed.

Hst Imager can be signed with following steps:
1. Open Terminal.
2. Change directory to where Hst Imager console is downloaded and extracted, e.g.:
```
cd ~/Downloads/hst-imager_v1.2.240-c26d3fb_console_macos_arm64
```
3. Run following command to sign Hst Imager using codesign: 
```
sudo codesign -s - -f hst.imager
```

## Usage

Hst Imager console application can be run from the command line using the `hst.imager` command.

Running `hst.imager` command without any arguments, will display available commands and options.

Example of displaying usage:
```
hst.imager
```

Example of displaying usage on MacOS and Linux:
```
./hst.imager
```

The command line options for the Hst Imager console application are listed in the following sections.

## Administrator privileges

Commands accessing physical drives requires administrator privileges:
- Windows: Run `hst.imager` command from Command Prompt started as Administrator.
- macOS and Linux: Run `./hst.imager` command from Terminal or shell with sudo, e.g. `sudo ./hst.imager list` to list physical drives.

Hst Imager will only allow access to removable or USB attached physical drives.

## UAE metadata support

UAE metadata is used by Amiga emulators like WinUAE and FS-UAE to support filenames with special characters as well as
comments and protection bits that are not supported by Windows, MacOS or Linux when using local directories as harddrives.

Hst Imager Console supports UAE metadata when copying files between local directories, image files or physical drives and
when extracting .zip, .lha and .lzx with special characters in filenames, comments and Amiga protection bits.

Hst Imager Console supports both UAEFSDB metadata file used by WinUAE and UAE metafiles used by FS-UAE.
Hst Imager will also automatically detect when UAE metadata files will be read and written by checking if source or destination
supports UAE metadata files.
The type of UAE metadata files to read and write can be changed by specifying the `--uaemetadata` option with values
`Auto`, `None`, `UaeFsDb` or `UaeMetafile`.
File system dir, copy, move and extract commands and recovery fs salvage command use `Auto` by default, which detects and
reads both UAEFSDB and UAE metafiles in local directories. If a file has both, UAEFSDB is used. When writing to a local
directory with `Auto`, the type of UAE metadata already used in each destination directory is written, UAEFSDB if none is
used, as UAEFSDB is supported by both WinUAE and FS-UAE Amiga emulators. New directories use the same type as their parent
directory and recovery fs salvage uses the type already used in the output directory.
File system attrib command only reads and writes UAE metadata for local directories, when the `--uaemetadata` option is specified.
With `Auto`, attrib sets Amiga protection bits, if the directory already has UAE metadata, and writes the type already used.

## Cache

Hst Imager console application uses a cache to speed up filesystem commands when reading and writing of disks.

A new cache is created when running each filesystem command, which is used to store 1MB blocks of data read from the disk or image file.
When a block is read from the disk or image file, it is stored in the cache and can be used for subsequent reads and writes to speed up the process.

Reading and writing 1MB blocks of data is faster than reading and writing smaller blocks of 512 bytes data, which filesystems usually read and write a lot of.
Therefore, using a cache can significantly speed up the process when reading and writing large files or disks.

When a filesystem command is complete, the cache is flushed/written to the disk or image file and cleared.
By default, disk cache is used, which will create a temporary file on disk to store the cache.

## PiStorm support

Hst Imager supports creating Master Boot Record partition with partition type 0x76 used as hard disk for PiStorm.

Example of adding a PiStorm partition of remaining space to Master Boot Record in a 4GB vhd image file using type 0x76:
```
hst.imager mbr part add 16gb.img 0x76 *
```

Example of adding a PiStorm partition of remaining space to Master Boot Record in a 4GB vhd image file using type pistormrdb, which will be translated to 0x76:
```
hst.imager mbr part add 16gb.img pistormrdb *
```

File system commands and Rigid Disk Block commands also supports PiStorm by adding `mbr` or `gpt` and partition number to physical disk or image paths. Guid Partition Table partitions are PiStorm RDB, if partition type is `3F82EEBC-87C9-4097-8165-89D6540557C0`.

Example of listing of files and directories in 16GB img image Master Boot Record partition 2 with PiStorm Rigid Disk Block partition DH0:
```
hst.imager fs dir 16gb.img\mbr\2\rdb\dh0
```

Example of copying files and subdirectories recursively from 16GB img image Master Boot Record partition 2 with PiStorm Rigid Disk Block partition DH0 to directory DH0:
```
hst.imager fs copy 16gb.img\mbr\2\rdb\dh0 dh0 --recursive
```

Example of initializing PiStorm Rigid Disk Block in a 16GB img image Master Boot Record partition 2:
```
hst.imager rdb init 16gb.img\mbr\2
```

Example of adding a bootable PDS3 partition of 500MB with device name DH0 to PiStorm Rigid Disk Block in 16GB img image Master Boot Record partition 2:
```
hst.imager rdb part add 16gb.img\mbr\2 DH0 PDS3 500mb --bootable
```

## Settings

Hst Imager console application has settings that can be changed with `hst.imager settings` command. Settings are stored in a json file in the user's home directory and are loaded when Hst Imager console application is started.

Following settings are available:
- `--all-physical-drives`: If true, all physical drives are listed and accessible. If false, only removable or USB attached physical drives are listed and accessible. Default is `false`.
- `--retries <retries>`: Number of retries when reading and writing. Default is `5`.
- `--force`: If true, forces reading and writing even if there are errors. This can be useful when reading and writing disks with bad sectors. Default is `false`.
- `--verify`: If true, verifies the data after writing. This can be useful to ensure that the data is written correctly and will make writing take longer to complete. Default is `false`.
- `--skip-unused-sectors`: If true, unused sectors are skipped when writing. This can speed up writing of disks with a lot of unused space. Default is `false`.
- `--use-cache`: If true, a cache is used when reading and writing. This can speed up reading and writing of disks. Default is `true`.

**Note changing settings affects both Hst Imager Gui and Console!**

Example of listing settings:
```
hst.imager settings list
```

Settings can be changed with `hst.imager settings update` command.

Example of changing all physical drives setting to true:
```
hst.imager settings update --all-physical-drives true
```

Example of changing skip unused sectors setting to true:
```
hst.imager settings update --skip-unused-sectors true
```

Example of changing use cache setting to true:
```
hst.imager settings update --use-cache true
```

## Source and destination paths 

Source and destination paths in Hst Imager console commands supports physical drive and image file paths.

Only a few imaging commands can only be used image file paths. 

## Imaging commands

### List physical drives

Lists physical drives. Requires administrator privileges.

Example of listing physical drives:
```
hst.imager list
```

### Display information about a physical drive or image file

Displays information about a physical drive or image file by reading Master Boot Record, Guid Partition Table and Rigid Disk Block and displays a table with partition tables present.

**Physical drives requires administrator privileges to read.**

Example of display information about a Windows physical drive disk 2:
```
hst.imager info \disk2
```

Example of display information about a Windows physical drive disk 2 Master Boot Record partition 2 containing PiStorm RDB:
```
hst.imager info \disk2\mbr\2
```

Example of display information about a Linux physical drive /dev/sdb:
```
hst.imager info /dev/sdb
```

Example of display information about an 4GB vhd image file:
```
hst.imager info 4gb.vhd
```

### Read disk to image file

Reads disk or part of (partition or custom) from a physical drive or an image file to an image file. 
This allows the entire disk to be read, a partition or a custom part of the disk providing a start offset and size to read.

**Physical drives requires administrator privileges.**

Supports reading to compressed gzip and zip image files using extensions: .gz and .zip.

Example of displaying usage for reading a physical drive to an image file:
```
hst.imager read \disk2 4gb.img
```

Example of reading a Master Boot Record partition 2 from a physical drive to an image file:
```
hst.imager read \disk2\mbr\2 part2.img
```

Example of reading a Master Boot Record partition 2 from a 4gb image to an image file:
```
hst.imager read 4gb.img\mbr\2 part2.img
```

Example of reading a Guid Partition Table partition 2 from a physical drive to an image file:
```
hst.imager read \disk2\gpt\2 part2.img
```

Example of reading a Rigid Disk Block partition 2 from a physical drive to an image file:
```
hst.imager read \disk2\rdb\2 part2.img
```

Example of reading a physical drive to an gzip compressed image file:
```
hst.imager read \disk2 4gb.img.gz
```

Example of reading Windows physical drive to 4gb.vhd image file:
```
hst.imager read \disk2 4gb.vhd
```

Example of reading Linux physical drive /dev/sdb to 4gb.vhd image file:
```
hst.imager read /dev/sdb 4gb.vhd
```

### Write image file to physical drive

Writes an image file to physical drive. Physical drives requires administrator privileges. Supports writing from compressed gzip, zip, xz and rar image files using extensions: .gz, .zip, .xz, .rar.

Example of displaying usage for writing an image file to a physical drive:
```
hst.imager write
```

Example of writing 4GB xz compressed image file to Windows physical drive disk 2:
```
hst.imager write 4gb.img.xz \disk2
```

Example of writing 4GB vhd image file to Windows physical drive disk 2:
```
hst.imager write 4gb.vhd \disk2
```

Example of writing 4GB vhd image file to Linux physical drive /dev/sdb:
```
hst.imager write 4gb.vhd /dev/sdb
```

### Format physical drive or image file

Formats physical drive or image file with Master Boot Record, Guid Partition Table, Rigid Disk Block or PiStorm RDB and adds partitions, which are formatted and ready to use. 

Formatting erases the first 10MB before initializing Master Boot Record, Guid Partition Table or Rigid Disk Block partition table.

For Master Boot Record and Guid Partition Table, one partition is added with size of physical drive or image file and formatted with file system FAT32, exFAT or NTFS.

For Rigid Disk Block, Professional File System `pfs3aio` (PDS\3 and PFS\3) and Fast File System (DOS\3 and DOS\7) are supported.
If file system PDS\3 or PFS\3 is used, then Professional File System `pfs3aio` is automatically downloaded from aminet.net by default unless another file system path is defined.
Professional File System partitions are formatted with filename size set to 107 by default, so it's not necessary to run `setfnsize` after formatting.

When partitioning, first `Workbench` partition will always have the size of 1GB to support Amiga's that can't access disks larger than 4GB at boot time.
Additional `Work` partitions are added for the remaining disk space with size up to 128GB.
- If Fast File System is used and it's version doesn't support large partitions, the `Workbench` partition is changed to 500MB and `Work` partition size is changed to a max of 2GB.
- If Fast File System is used and it's version doesn't support DOS\7 long filenames then it's changed to DOS\3.

File system path for formatting Rigid Disk Block supports .lha, .iso, .adf and file system files like `pfs3aio` and `FastFileSystem`.
- If an .adf or .lha file is set as file system path, then Hst Imager will use the highest version of any file system files found in the .adf or .lha file.
- If an .iso file is set as file system path, then Hst Imager will use the highest version of any file system files found in the .iso including file system files from any .adf file found within the .iso file. 

For PiStorm RDB, format type `pistorm` or `pistormmbr` initializes the disk with Master Boot Record, one partition of size 1GB is added for boot and a second partition is added with type `0x76` formatted same way as Rigid Disk Block is formatted described above.

For PiStorm RDB with format type `pistormgpt`, the disk is initialized with Guid Partition Table, one partition of size 1GB is added for boot and a second partition is added with type `3F82EEBC-87C9-4097-8165-89D6540557C0` formatted same way as Rigid Disk Block is formatted described above.

Example of displaying usage for formatting physical drive or image file:
```
hst.imager format
```

Example of formatting Windows physical drive disk 2 with Master Boot Record and FAT32 file system:
```
hst.imager format \disk2 mbr fat32
```

Example of formatting Windows physical drive disk 2 with Master Boot Record and FAT32 file system with partition size of 4GB:
```
hst.imager format \disk2 mbr fat32 -s 4gb
```

Example of formatting 16GB vhd image file with Master Boot Record and exFAT file system:
```
hst.imager format 16gb.vhd mbr exfat
```

Example of formatting Windows physical drive disk 2 with Guid Partition Table and NTFS file system:
```
hst.imager format \disk2 gpt ntfs
```

Example of formatting Windows physical drive disk 2 with Rigid Disk Block and PFS\3 file system (direct scsi):
```
hst.imager format \disk2 rdb pds3
```

Example of formatting Windows physical drive disk 2 with Rigid Disk Block and DOS\7 file system from AmigaOS 3.2 Install .adf file:
```
hst.imager format \disk2 rdb dos7 --file-system-path Install3.2.adf
```

Example of formatting Windows physical drive disk 2 with Rigid Disk Block and DOS\7 file system from AmigaOS 3.2 .iso file:
```
hst.imager format \disk2 rdb dos7 --file-system-path AmigaOS3.2CD.iso
```

Example of formatting Windows physical drive disk 2 for PiStorm with a 1GB FAT32 formatted boot partition and a PiStorm RDB partition (0x76) formatted with Rigid Disk Block using PFS\3 file system (direct scsi):
```
hst.imager format \disk2 pistorm pds3
```

Example of formatting Windows physical drive disk 2 for PiStorm with Guid Partition Table, a 1GB FAT32 formatted boot partition and a PiStorm RDB partition (3F82EEBC-87C9-4097-8165-89D6540557C0) formatted with Rigid Disk Block using PFS\3 file system (direct scsi):
```
hst.imager format \disk2 pistormgpt pds3
```

### Compare physical drive and image file

Compares physical drive and image file and check if they are identical. Physical drives requires administrator privileges. Supports comparing from compressed gzip, zip, xz and rar image files using extensions: .gz, .zip, .xz, .rar.

Example of displaying usage for writing an image file to a physical drive:
```
hst.imager compare
```

Example of comparing 4GB vhd image file and Windows physical drive disk 2:
```
hst.imager compare 4gb.vhd \disk2
```

Example of comparing 4GB vhd image file and Linux physical drive /dev/sdb:
```
hst.imager compare 4gb.vhd /dev/sdb
```

Example of comparing 4GB vhd image file and 4GB img image file:
```
hst.imager compare 4gb.vhd 4gb.img
```

Example of comparing 4GB vhd image file and 4GB gzip compressed img image file:
```
hst.imager compare 4gb.vhd 4gb.img.gz
```

Example of comparing Master Boot Record partition 2 on a physical drive and an image file:
```
hst.imager compare \disk2\mbr\2 part2.img
```

Example of comparing Master Boot Record partition 2 on a 4gb image and an image file:
```
hst.imager compare 4gb.img\mbr\2 part2.img
```

Example of comparing Guid Partition Table partition 2 on a physical drive and an image file:
```
hst.imager compare \disk2\gpt\2 part2.img
```

Example of comparing Rigid Disk Block partition 2 on a physical drive and an image file:
```
hst.imager compare \disk2\rdb\2 part2.img
```

### Transfer from one image file to another

Transfer converts, imports and exports from one image file to another. Supports transferring from compressed gzip, zip, xz and rar image files using extensions: .gz, .zip, .xz, .rar.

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

Example of transfer converting 4GB gzip compressed image file to img image file:
```
hst.imager transfer 4gb.img.gz 4gb.img
```

Example of transfer exporting a Rigid Disk Block partition 2 from 4GB vhd image file to an image file:
```
hst.imager transfer 4gb.vhd\rdb\2 part2.img
```

Example of transfer importing an image file to Rigid Disk Block partition 2 in 4GB vhd image file:
```
hst.imager transfer 4gb.vhd\rdb\2 part2.img
```

### Create a disk image file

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

### Optimize image file size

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

## File system commands

File system commands support following types as source path:
- Physical drives: Physical drives attached via USB.
- Image files: IMG or VHD image files.
- Archives: LHA, LZX and ZIP archives.
- ADF images: Amiga Disk File images.
- CD images: ISO 9660 cd images.

Source path can further more point to following paths within it self, e.g.:
- c:\users\me\documents\games: Local directory 'users\me\documents\games' in drive C:.
- disk2\rdb\dh0\c: Physical drive, Rigid Disk Block's DH0 partition and file system directory 'c'.
- disk2\rdb\dh0\c\AddBuffers: Physical drive disk2, Rigid Disk Block's DH0 partition and file 'AddBuffers' in directory 'c'.
- disk2\rdb\dh0\*.info: Physical drive disk2, Rigid Disk Block's DH0 partition and files matching '*.info'.
- test.lha\games: LHA archive, subdirectory 'games'.
- test.lha\games\*.info: LHA archive, subdirectory 'games' and files matching '*.info'.

File system commands support following types as destination path:
- Physical drives: Physical drives attached via USB.
- Image files: IMG or VHD image files.

Destination path can only point to a directory, e.g.:
- c:\users\me\documents\games: Local directory 'users\me\documents\games' in drive C:.
- disk2\rdb\dh0\c: Physical drive, Rigid Disk Block's DH0 partition and file system directory 'c'.

If destination path directory specified doesn't exist, it will be created.

### List directories and files in a file system

Example of displaying usage for listing of files and subdirectories in a file system:
```
hst.imager fs dir
```

Example of listing of files and directories in ADF file test.adf:
```
hst.imager fs dir test.adf
```

Example of listing of files and directories in ADF file test.adf subdirectory c:
```
hst.imager fs dir test.adf\c
```

Example of listing of files and directories in 16GB img image file Rigid Disk Block partition DH0:
```
hst.imager fs dir 16gb.img\rdb\dh0\s
```

Example of listing of files and directories in local directory "dh0" with Amiga names, comments and protection bits read from UAEFSDB metadata files and UAE metafiles, which are detected automatically:
```
hst.imager fs dir dh0
```

Example of listing of files and directories in local directory "dh0" with Amiga protection bits read only from UAEFSDB metadata files used by WinUAE Amiga emulator:
```
hst.imager fs dir dh0 --uaemetadata UaeFsDb
```

### Copy directories and files from source to destination file system

Example of displaying usage for copying files and subdirectories from source to destination file system:
```
hst.imager fs copy
```

Example of copying files and subdirectories recursively from directory test to test.adf disk image:
```
hst.imager fs copy test test.adf --recursive
```

Example of copying files and subdirectories recursively from 16GB img image file Rigid Disk Block partition DH0 to directory DH0:
```
hst.imager fs copy 16gb.img\rdb\dh0 dh0 --recursive
```

Example of copying files and subdirectories recursively from directory DH0 to 16GB img image file Rigid Disk Block partition DH0:
```
hst.imager fs copy dh0 16gb.img\rdb\dh0 --recursive
```

Example of copying files and subdirectories recursively from directory DH0 to 16GB img image file Rigid Disk Block partition DH0 temp directory and create temp directory if it doesn't exist:
```
hst.imager fs copy dh0 16gb.img\rdb\dh0\temp --recursive --makedir
```

Example of copying files and subdirectories recursively from directory DH0 to 16GB img image file Rigid Disk Block partition DH0 and read UAE metafile used by FS-UAE Amiga emulator:
```
hst.imager fs copy dh0 16gb.img\rdb\dh0 --recursive --uaemetadata=UaeMetafile
```

Example of copying files and subdirectories recursively from 16GB img image file Rigid Disk Block partition DH0 to directory DH0 and write UAE metafile used by FS-UAE Amiga emulator:
```
hst.imager fs copy 16gb.img\rdb\dh0 dh0 --recursive --uaemetadata=UaeMetafile
```

### Move directories and files from source to destination file system

Moves a file or subdirectory from the source path to the destination path. Moving between paths on the same media renames or relocates the entry. Moving between different media copies the entry and removes it from the source.

Example of displaying usage for moving a file or subdirectory:
```
hst.imager fs move
```

Example of moving a file from one directory to another in a local file system:
```
hst.imager fs move dh0\file.txt dh0\games
```

Example of renaming a file in a local file system:
```
hst.imager fs move dh0\file.txt dh0\renamed.txt
```

Example of renaming a file in an image file Rigid Disk Block partition DH0:
```
hst.imager fs move 16gb.img\rdb\dh0\file.txt 16gb.img\rdb\dh0\renamed.txt
```

Example of moving a file from a local file system to an image file Rigid Disk Block partition DH0:
```
hst.imager fs move dh0\file.txt 16gb.img\rdb\dh0\games
```

Example of moving a file from a local file system to an image file Rigid Disk Block partition DH0 games directory and create games directory if it doesn't exist:
```
hst.imager fs move dh0\file.txt 16gb.img\rdb\dh0\games --makedir
```

Example of moving a file and overwriting an existing destination file:
```
hst.imager fs move dh0\file.txt 16gb.img\rdb\dh0\games --force
```

Example of moving a file and reading or writing UAE metadata used by FS-UAE Amiga emulator:
```
hst.imager fs move 16gb.img\rdb\dh0\file.info dh0 --uaemetadata=UaeMetafile
```

### Extract directories and files from source to destination file system

Example of displaying usage for extracting files and subdirectories from source to destination file system:
```
hst.imager fs extract
```

Example of extracting files and subdirectories recursively from zip archive myfiles.zip file to test.adf disk image:
```
hst.imager fs extract myfiles.zip test.adf
```

Example of extracting files and subdirectories recursively from lha archive whdload.lha file to 16GB img image file Rigid Disk Block partition DH0:
```
hst.imager fs extract whdload.lha 16gb.img\rdb\dh0
```

Example of extracting files and subdirectories recursively from Amiga OS 3.2 iso file to 16GB img image file Rigid Disk Block partition DH0:
```
hst.imager fs extract amigaos3.2.iso 16gb.img\rdb\dh0
```

Example of extracting files and subdirectories recursively from Amiga OS 3.2 iso file to 16GB img image file Rigid Disk Block partition DH0 temp directory and create temp directory if it doesn't exist:
```
hst.imager fs extract amigaos3.2.iso 16gb.img\rdb\dh0\temp --makedir
```

Example of extracting files and subdirectories recursively from lha archive whdload.lha file to local directory whdload and write UAE metafile used by FS-UAE Amiga emulator:
```
hst.imager fs extract whdload.lha whdload --uaemetadata=UaeMetafile
```

### Create a directory in a file system.

Example of displaying usage for creating a directory in a file system:
```
hst.imager fs mkdir
```

Example of creating a "games" directory in 16GB img image file Master Boot Record partition 1:
```
hst.imager fs mkdir 16gb.img\mbr\1\games
```

Example of creating a "games" directory in 16GB img image file Rigid Disk Block partition DH0:
```
hst.imager fs mkdir 16gb.img\rdb\dh0\games
```

### Set attributes or protection bits of directories and files in a file system.

Attributes are added with `+`, removed with `-` and set exactly without `+` or `-`, e.g. `+s`, `-wd` or `rwed`.
Amiga file systems use protection bits `hsparwed`, FAT and NTFS use Windows attributes `rash` and local directories use Windows attributes `rash` on Windows and Unix permissions `rwx` or octal mode (e.g. `755`) on macOS and Linux.
Amiga protection bits can be set for local directories and files with `--uaemetadata`, which are written to UAE metadata (UAEFSDB or UAE metafile).
A path to a directory sets attributes of the directory, a path with wildcard sets attributes of matching entries and `--recursive` also sets attributes of entries in subdirectories.

Example of displaying usage for setting attributes in a file system:
```
hst.imager fs attrib --help
```

Example of setting script protection bit for "startup-sequence" file in 16GB img image file Rigid Disk Block partition DH0:
```
hst.imager fs attrib 16gb.img\rdb\dh0\s\startup-sequence +s
```

Example of removing write and delete protection bits for "c" directory and all files and subdirectories in it in 16GB img image file Rigid Disk Block partition DH0:
```
hst.imager fs attrib 16gb.img\rdb\dh0\c -w -d --recursive
```

Example of setting only read and execute protection bits for all files in "c" directory in 16GB img image file Rigid Disk Block partition DH0:
```
hst.imager fs attrib 16gb.img\rdb\dh0\c\* re
```

Example of setting only read, write, execute and delete protection bits for all files in local directory "dh0\c" written to UAEFSDB used by WinUAE Amiga emulator:
```
hst.imager fs attrib dh0\c\* rwed --uaemetadata UaeFsDb
```

Example of setting read-only and hidden attributes for "boot.ini" file in 16GB img image file Master Boot Record partition 1:
```
hst.imager fs attrib 16gb.img\mbr\1\boot.ini +rh
```

Example of setting script protection bit for "startup-sequence" file in local directory "dh0" written to UAE metafile used by FS-UAE Amiga emulator:
```
hst.imager fs attrib dh0\s\startup-sequence +s --uaemetadata UaeMetafile
```

### Set date of directories and files in a file system

Sets date of directories and files in Amiga, FAT, exFAT and NTFS file systems and local directories.
Date is local time in format `yyyy-MM-dd`, `yyyy-MM-dd HH:mm` or `yyyy-MM-dd HH:mm:ss`. Use `now` for current date and time. Amiga file systems support dates from 1978-01-01.
A path to a directory sets date of the directory, a path with wildcard sets date of matching entries and `--recursive` also sets date of entries in subdirectories.
Date is also updated in UAE metafiles, if they exist for local directories and files. UAEFSDB doesn't store dates.

Example of displaying usage for setting date in a file system:
```
hst.imager fs date --help
```

Example of setting date for "startup-sequence" file in 16GB img image file Rigid Disk Block partition DH0:
```
hst.imager fs date 16gb.img\rdb\dh0\s\startup-sequence "1993-04-05 06:07:08"
```

Example of setting current date and time for "c" directory and all files and subdirectories in it in 16GB img image file Rigid Disk Block partition DH0:
```
hst.imager fs date 16gb.img\rdb\dh0\c now --recursive
```

### Set comment of directories and files in a file system

Sets comment of directories and files in Amiga file systems. Comments can have up to 79 characters and an empty comment `""` removes the comment.
Comments for local directories and files are written to UAE metadata using the type already used in the directory or UAEFSDB, if none is used. Use `--uaemetadata` to set type of UAE metadata.
A path to a directory sets comment of the directory, a path with wildcard sets comment of matching entries and `--recursive` also sets comment of entries in subdirectories.

Fast File System with long filenames (DOS\6 and DOS\7) has limitations: an existing comment can't be removed, and some comments can't be set depending on length of the name and current comment. An error is shown and the comment is not changed, when it's not supported.

Example of displaying usage for setting comment in a file system:
```
hst.imager fs comment --help
```

Example of setting comment for "startup-sequence" file in 16GB img image file Rigid Disk Block partition DH0:
```
hst.imager fs comment 16gb.img\rdb\dh0\s\startup-sequence "Modified for WHDLoad"
```

Example of removing comment for all files in "c" directory in 16GB img image file Rigid Disk Block partition DH0:
```
hst.imager fs comment 16gb.img\rdb\dh0\c\* ""
```

### Create link to directory or file in a file system

Creates a link to an existing directory or file in an Amiga file system. Links are hard links, except for Smart File System, which creates soft links.
Target path is a path in the same file system using `/` as separator. It's relative to the directory of the link or absolute, if it starts with `/`.
Links are currently not listed by `fs dir` and are skipped by other file system commands like `fs copy`, `fs attrib`, `fs date` and `fs comment`.

Example of displaying usage for creating a link in a file system:
```
hst.imager fs mklink --help
```

Example of creating link "list" in "c" directory to "dir" file in same directory in 16GB img image file Rigid Disk Block partition DH0:
```
hst.imager fs mklink 16gb.img\rdb\dh0\c\list dir
```

Example of creating link "docs" in root directory to "help" directory in "work" directory in 16GB img image file Rigid Disk Block partition DH0:
```
hst.imager fs mklink 16gb.img\rdb\dh0\docs /work/help
```

## ADF commands

### Create Amiga Disk File disk image

Create ADF file and format with disk name and make it bootable.

Example of displaying usage for creating ADF disk image file:
```
hst.imager adf create
```

Example of creating an blank ADF disk image file:
```
hst.imager adf create test2.adf
```

Example of creating an ADF disk image file and formatting it with disk name `BlankFloppy`:
```
hst.imager adf create test2.adf --format --name BlankFloppy
```

## Master Boot Record commands

### Read Master Boot Record information

Reads Master Boot Record from sector 0 and displays a table with partitions.

Example of displaying usage for reading Master Boot Record information:
```
hst.imager mbr info
```

Example of reading Master Boot Record information of a 4GB vhd image file:
```
hst.imager mbr info 4gb.vhd
```

### Initialize Master Boot Record

Initializes a new Master Boot Record. Existing Master Boot Record will be overwritten.

Example of displaying usage for initializing a new Master Boot Record:
```
hst.imager mbr init
```

Example of initializing Master Boot Record in a 4GB vhd image file:
```
hst.imager mbr init 4gb.vhd
```

### Add partition to Master Boot Record

Adds a partition to Master Boot Record with a defined size.

Automatically select next available start sector, if not defined

Example of displaying usage for adding a partition to Master Boot Record:
```
hst.imager mbr part add
```

Example of adding a FAT32 partition of 100MB to Master Boot Record in a 4GB vhd image file:
```
hst.imager mbr part add 4gb.vhd FAT32 100mb
```

Example of adding a FAT32 partition of remaining space to Master Boot Record in a 4GB vhd image file:
```
hst.imager mbr part add 4gb.vhd FAT32 *
```

### Clone partition from Master Boot Record to same or other Master Boot Record partition.

Clone a partition from Master Boot Record to same or other Master Boot Record partition by copying the partition contents.

Example of cloning a partition 1 from 4GB vhd image file to 16GB vhd image file partition 2:
```
hst.imager mbr part clone 4gb.vhd 1 16gb.vhd 2
```
 
Example of cloning a partition 1 from 4GB vhd image file to same image file partition 2:
```
hst.imager mbr part clone 4gb.vhd 1 4gb.vhd 2
```

### Delete partition from Master Boot Record

Deletes a partition from Master Boot Record.

Example of displaying usage for deleting a partition from Master Boot Record:
```
hst.imager mbr part del
```

Example of delete partition number 1 from Master Boot Record in a 4GB vhd image file:
```
hst.imager mbr part del 4gb.vhd 1
```

### Export partition from Master Boot Record to file

Export a partition from Master Boot Record to a file.

Example of exporting partition 1 from 4GB vhd image file a file:
```
hst.imager mbr part export 4gb.vhd 1 partition1.vhd
```

### Format partition in Master Boot Record

Formats a partition in Master Boot Record.

Example of displaying usage for formatting a partition in Master Boot Record:
```
hst.imager mbr part format
```

Example of formatting partition number 1 with label "Empty" in Master Boot Record in a 4GB vhd image file:
```
hst.imager mbr part format 4gb.vhd 1 Empty
```

### Import partition from file to Master Boot Record

Import a partition from a file to Master Boot Record.

Example of importing a partition from a file to 4GB vhd image file partition 1:
```
hst.imager mbr part import partition1.vhd 4gb.vhd 1 
```

## Guid Partition Table commands

### Read Guid Partition Table information

Reads Guid Partition Table from disk sectors 0-63 and displays a table with partitions.

Example of displaying usage for reading Guid Partition Table information:
```
hst.imager gpt info
```

Example of reading Guid Partition Table information of a 4GB vhd image file:
```
hst.imager gpt info 4gb.vhd
```

### Initialize Guid Partition Table

Initializes a new Guid Partition Table. Existing Guid Partition Table will be overwritten.

Example of displaying usage for initializing a new Guid Partition Table:
```
hst.imager gpt init
```

Example of initializing Guid Partition Table in a 4GB vhd image file:
```
hst.imager gpt init 4gb.vhd
```

### Add partition to Guid Partition Table

Adds a partition to Guid Partition Table with a defined size.

Automatically select next available start sector, if not defined

Example of displaying usage for adding a partition to Guid Partition Table:
```
hst.imager gpt part add
```

Example of adding a NTFS partition of 500MB to Guid Partition Table with label "Empty" in a 4GB vhd image file:
```
hst.imager gpt part add 4gb.vhd NTFS Empty 500mb
```

Example of adding a NTFS partition of remaining space to Guid Partition Table with label "Empty" in a 4GB vhd image file:
```
hst.imager gpt part add 4gb.vhd NTFS Empty *
```

### Delete partition from Guid Partition Table

Deletes a partition from Guid Partition Table.

Example of displaying usage for deleting a partition from Guid Partition Table:
```
hst.imager gpt part del
```

Example of delete partition number 1 from Guid Partition Table in a 4GB vhd image file:
```
hst.imager gpt part del 4gb.vhd 1
```

### Format partition in Guid Partition Table

Formats a partition in Guid Partition Table.

Example of displaying usage for formatting a partition in Guid Partition Table:
```
hst.imager gpt part format
```

Example of formatting partition number 1 with NTFS file system and label "Empty" in Guid Partition Table in a 4GB vhd image file:
```
hst.imager gpt part format 4gb.vhd 1 NTFS Empty
```

## Rigid Disk Block commands

### Read Rigid Disk Block information

Reads Rigid Disk Block from sector 0-15 and displays a table with partitions.

Example of displaying usage for reading Rigid Disk Block information:
```
hst.imager rdb info
```

Example of reading Rigid Disk Block information from a 4GB vhd image file:
```
hst.imager rdb info 4gb.vhd
```

### Initialize Rigid Disk Block

Initializes a new Rigid Disk Block. **Existing Rigid Disk Block will be overwritten!**

Example of displaying usage for initializing Rigid Disk Block:
```
hst.imager rdb init
```

Example of initializing Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb init 4gb.vhd
```

Example of initializing Rigid Disk Block using cylinders, heads and sectors in a 4GB vhd image file:
```
hst.imager rdb init 4gb.vhd -chs 800,16,63
```

### Resize Rigid Disk Block

Resizes Rigid Disk Block by default to largest size or to a specified size.

Rigid Disk Block will automatically be resized to smallest when specifying a size that is smaller than highest used cylinder and will also be resized to largest size when specifying a size that is larger than disk size.

Example of displaying usage for resize Rigid Disk Block:
```
hst.imager rdb resize
```

Example of resizing Rigid Disk Block to largest size of 4GB vhd image file:
```
hst.imager rdb resize 4gb.vhd
```

Example of resizing Rigid Disk Block to largest size of Windows physical drive 1:
```
hst.imager rdb resize \disk1
```

Example of resizing Rigid Disk Block to 32GB in size of 64GB vhd image file:
```
hst.imager rdb resize 64gb.vhd --size 32gb
```

### Update Rigid Disk Block

Updates Rigid Disk Block properties:
- Flags
- Host id
- Disk product
- Disk revision
- Disk vendor

Example of displaying usage for updating Rigid Disk Block:
```
hst.imager rdb update
```

Example of updating flags property to 7 in Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb update 4gb.vhd --flags 7
```

### Add file system to Rigid Disk Block

Adds a file system to Rigid Disk Block.

Example of displaying usage for adding file system to Rigid Disk Block:
```
hst.imager rdb fs add
```

Example of adding a file system with dos type PDS3 to Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb fs add 4gb.vhd pfs3aio PDS3
```

### Delete file system from Rigid Disk Block

Deletes a file system from Rigid Disk Block.

Example of displaying usage for deleting a file system from Rigid Disk Block:
```
hst.imager rdb fs del
```

Example of deleting file system number 1 from Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb fs del 4gb.vhd 1
```

### Export file system from Rigid Disk Block

Exports a file system from Rigid Disk Block.

Example of displaying usage for exporting a file system from Rigid Disk Block:
```
hst.imager rdb fs export
```

Example of exporting file system number 1 to file pfs3aio from Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb fs export 4gb.vhd 1 pfs3aio
```

### Import file systems to Rigid Disk Block

Imports file systems from physical drive, image file or Amiga Disk File (.adf) to Rigid Disk Block.

Example of displaying usage for importing file systems to Rigid Disk Block:
```
hst.imager rdb fs import
```

Example of importing file systems from a Windows physical drive disk 2 to Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb fs import 4gb.vhd disk2
```

Example of importing file systems from a 16GB vhd image file to Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb fs import 4gb.vhd 16gb.vhd
```

Example of importing FastFileSystem with DOS-type DOS3 from Amiga OS 3.1 install disk .adf to Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb fs import 4gb.vhd amiga-os-310-install.adf --dos-type DOS3 --name FastFileSystem
```

Example of importing FastFileSystem with DOS-type DOS7 from Amiga OS 3.2 install disk .adf to Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb fs import 4gb.vhd install3.2.adf --dos-type DOS7 --name FastFileSystem
```

### Update file system in Rigid Disk Block

Updates file system properties in Rigid Disk Block:
- DOS type
- File system name
- File system data

DOS Type updates will also update partitions using Dos type defined for file system.

Example of displaying usage for updating a file system in Rigid Disk Block:
```
hst.imager rdb fs update
```

Example of updating file system number 1 with dos type property to PFS3 in Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb fs update 4gb.vhd 1 --dos-type PFS3
```

Example of updating file system number 1 with data from file in Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb fs update 4gb.vhd 1 --path pfs3aio
```

### Add partition to Rigid Disk Block

Adds a partition to Rigid Disk Block with a defined size and following optional options:
- Reserved
- Pre alloc
- Buffers
- Max transfer
- Mask
- No mount
- Bootable
- Priority

Max transfer and mask can be either integer or hex value, e.g. integer value `130560` or hex value `0x1fe00` for max transfer.

Automatically select next available start cylinder.

Example of displaying usage for add partition to Rigid Disk Block:
```
hst.imager rdb part add
```

Example of adding a bootable PDS3 partition of 100MB with device name DH0 to Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb part add 4gb.vhd DH0 PDS3 100mb --bootable
```

Example of adding a PDS3 partition of remaining space with device name DH0 to Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb part add 4gb.vhd DH0 PDS3 *
```

### Delete partition from Rigid Disk Block

Deletes a partition from Rigid Disk Block.

Example of displaying usage for deleting a partition from Rigid Disk Block:
```
hst.imager rdb part del
```

Example of delete partition number 1 from Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb part del 4gb.vhd 1
```

### Export partition from Rigid Disk Block

Exports a partition from Rigid Disk Block to a hard file .hdf.

Example of displaying usage for exporting a partition from Rigid Disk Block:
```
hst.imager rdb part export
```

Example of exporting partition number 1 to dh0.hdf hard file from Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb part export 4gb.vhd 1 dh0.hdf
```

### Format partition in Rigid Disk Block

Formats a partition in Rigid Disk Block.

Example of displaying usage for formatting a partition in Rigid Disk Block:
```
hst.imager rdb part format
```

Example of formatting partition number 1 with volume name "Workbench" in Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb part format 4gb.vhd 1 Workbench
```

### Import partition to Rigid Disk Block

Imports a partition to Rigid Disk Block from a hard file .hdf.

**Imported partition will use heads and sectors as defined in the Rigid Disk Block. If the imported partition uses different heads or sectors, the contents of partition will not work properly.**

Example of displaying usage for importing a partition to Rigid Disk Block:
```
hst.imager rdb part import
```

Example of importing partition from dh0.hdf hard file with device name DH0 and dos type PDS3 to Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb part import dh0.hdf 4gb.vhd DH0 PDS3
```

### Kill partition in Rigid Disk Block

Kills and restores a partition in Rigid Disk Block. Inspired by killpart from Thomas Rapp on EAB forum http://eab.abime.net/showthread.php?t=69128.

A killed partition will appear as unformatted in Amiga OS.

When killing a partition, current boot bytes are displaying, which can be used to restore partition.

Example of displaying usage for killing a partition in Rigid Disk Block:
```
hst.imager rdb part kill
```

Example of killing partition number 1 with boot bytes hex values 00000000 in Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb part kill 4gb.vhd 1 00000000
```

Example of restoring partition number 1 with PFS3 boot bytes hex values 50465301 in Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb part kill 4gb.vhd 1 50465301
```

### Move partition in Rigid Disk Block

Move a partition in Rigid Disk Block by copying the partitions cylinders to a new start cylinder. 

Example of displaying usage for moving a partition in Rigid Disk Block:
```
hst.imager rdb part move
```

Example of moving partition number 2 to start cylinder 1000 in Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb part move 4gb.vhd 2 1000
```

Example of moving partition number 2 to start cylinder 1000 in physical drive 1 Rigid Disk Block:
Example of formatting physical drive 1 with Guid Partition Table and NTFS formatted partition as large as physical drive 1:
```
hst.imager rdb part move \disk1 2 1000
```

### Update partition in Rigid Disk Block

Updates partition properties in Rigid Disk Block:
- Name
- DOS Type
- Reserved
- Pre alloc
- Buffers
- Max transfer
- Mask
- No mount
- Bootable
- Priority

Max transfer and mask can be either integer or hex value, e.g. integer value `130560` or hex value `0x1fe00` for max transfer.

Example of displaying usage for updating a partition in Rigid Disk Block:
```
hst.imager rdb part update
```

Example of updating partition number 1 setting bootable property to true in Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb part update 4gb.vhd 1 --bootable true
```

Example of updating partition number 1 setting max transfer property to 130560 in Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb part update 4gb.vhd 1 --max-transfer 130560
```

Example of updating partition number 1 setting max transfer property to hex value 0x1fe00 in Rigid Disk Block in a 4GB vhd image file:
```
hst.imager rdb part update 4gb.vhd 1 --max-transfer 0x1fe00
```