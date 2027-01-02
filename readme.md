<p align="center">
  <img src="assets/hst-imager-icon.png" alt="Hst Imager icon" width="128" height="159">
</p>

<h1 align="center">Hst Imager</h1>

<p align="center">
  An imaging tool for Windows, macOS and Linux to read and write disk images to and from physical drives.
</p>

---

Hst Imager is an imaging tool to read and write disk images to and from physical drives. It supports reading from .rar, .zip, .gz, .xz compressed image files when writing to physical drive and writing to .zip, .gz compressed image files when reading from physical drive.

This tool can be used to create new disk images or create images of physical drives like hard disks, SSD, CF- and MicroSD-cards for backup and/or modification and then write them to physical drives.

> **Warning**
> Hst Imager has been tested extensively regarding it's raw disk access.
> However it's highly recommended to make a backup of your physical drive or image file, so your working with a copy in case Hst Imager might corrupt it.
> **YOU HAVE BEEN WARNED NOW!**

> **Warning**
> Hst Imager filters out fixed disks, so only USB attached physical drives are accessible. Be very sure to select the correct physical drive. Otherwise Hst Imager might destroy your disk and it's file system.
> Raw disk access requires administrator privileges, so you need to run as administrator or with sudo.

## Supported operating systems

Hst Imager supports following operating systems:
- Windows
- macOS
- Linux

## Versions

Hst Imager comes as a gui and a console version.

### Gui

[<img src="assets/hst-imager-gui.png" width="50%" alt="Hst Imager Gui" />](src/Hst.Imager.AvaloniaApp#hst-imager-gui)

See [Hst Imager Gui](src/Hst.Imager.AvaloniaApp#hst-imager-gui) page for installation and usage of Hst Imager Gui.

### Console

[<img src="assets/hst-imager-console.png" width="50%" alt="Hst Imager Console" />](src/Hst.Imager.ConsoleApp#hst-imager-console)

See [Hst Imager Console](src/Hst.Imager.ConsoleApp#hst-imager-console) page for installation and usage of Hst Imager Console.

## Code signing

Releases of Hst Imager are built from the source code in this repository by GitHub Actions and code signed as part of the build:
- Windows: Gui and console apps are signed with [Azure Artifact Signing](https://learn.microsoft.com/azure/artifact-signing/).
- macOS: Gui and console apps are signed with an Apple Developer ID certificate and notarized by Apple.
- Linux: Releases are not code signed.

## Features

Hst Imager Gui comes with following features:
- List physical drives.
- Read information from physical drive or image file listing partitions, types, file systems and offsets (supports writing .rar, .zip, .gz, .xz compressed image files).
- Read disk to image file (supports writing to .zip, .gz, compressed image files).
- Write image file to physical drive (supports reading from .rar, .zip, .gz, .xz compressed image files).
- Compare physical drive and image file.
- Transfer from one image file to another. This includes converting, importing and exporting from one image file to another and between .img/.hdf and .vhd (supports reading from .rar, .zip, .gz, .xz compressed image files).
- Create .img/.hdf and .vhd disk image file.
- Optimize image file size.
- Format physical drive or image file with Master Boot Record, Guid Partition Table or Rigid Disk Block partition table, add partitions and format them.

Hst Imager Console version comes with following additional features:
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
  - Export partition from Master Boot Record to file.
  - Delete partition from Master Boot Record.
  - Format partition in Master Boot Record.
  - Import partition from file to Master Boot Record partition.
  - Clone partition from Master Boot Record to same or other Master Boot Record partition.
  - Move partition in Master Boot Record.
  - Resize partition in Master Boot Record including its FAT32, NTFS, exFAT or ext2/3/4 file system.
- Guid Partition Table:
  - Read Guid Partition Table information.
  - Initialize Guid Partition Table.
  - Add partition to Guid Partition Table.
  - Delete partition from Guid Partition Table.
  - Format partition in Guid Partition Table.
  - Move partition in Guid Partition Table.
  - Resize partition in Guid Partition Table including its FAT32, NTFS, exFAT or ext2/3/4 file system.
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
  - Resize partition in Rigid Disk Block including its file system.
  - Calculate min size of partition in Rigid Disk Block.
  - Update partition in Rigid Disk Block.
  - Backup Rigid Disk Block to file.
  - Restore Rigid Disk Block from file.

**Read and write to and from physical drives requires administrative rights on Windows, macOS and Linux.**

## Img file format

Img file format is a raw dump of hard disks, SSD, CF- and MicroSD-cards and consists of a sector-by-sector binary copy of the source.

Creating an .img image file from a 64GB CF-card using Hst Imager will require 64GB of free disk space on the specified destination path.

By default Hst Imager creates sparse .img files, so zero filled (unused) sectors are skipped, when creating an .img image resulting in a much smaller image file.
See section [Sparse files](#sparse-files) for more information about sparse files.

## Vhd file format

Vhd file format is a virtual hard disk drive with fixed and dynamic sizes.

Fixed sized vhd file pre-allocates the requested size when created same way as .img file format.

Dynamic sized vhd file only allocates storage to store actual data. Unused or zero filled parts of vhd file are not allocated resulting in smaller image files compared to img image files.

Creating a dynamic sized vhd image file from a 64GB CF-card using Hst Imager will only require free disk space on the specified destination path matching disk space used on source physical drive. Zero filled (unused) sectors are skipped, when creating a vhd image resulting in a much smaller image file.

## Sparse files

Sparse files are files that allow for efficient storage of data by only allocating disk space for the non-empty parts of the file. This can be particularly useful when dealing with large files that contain a lot of empty or zero-filled data.

Hst Imager supports creating sparse files when reading physical disk to an image file, creating disk image file or when transferring from one image file to another.

A sparse file is not a regular file and might not be supported by all file systems, operating systems or applications. When a sparse file is created at a destination that does not support sparse files, the resulting file will be a regular file with the same size, but with all the zero filled (unused) sectors allocated.

When Hst Imager writes to a sparse file, it will only allocate disk space for the non-empty parts of the file, resulting in smaller image files compared to regular .img image files.

**Copying a sparse file will "expand" the file, so the resulting file will be a regular file with the same size as the original sparse file, but with all the zero filled (unused) sectors allocated.**

**The sparse file can only be copied by creating a new disk image file and transfer from one sparse file to another.**

A sparse file can be moved or renamed without affecting the sparse nature of the file.

Sparse files can be enabled or disabled in Hst Imager settings.

## Amiga support

Hst Imager supports Amiga Rigid Disk Block (RDSK, partition table used by Amiga computers) and can initialize new Rigid Disk Block and modify existing Rigid Disk Block.

Reading an Amiga hard drive to an image files is very useful with Amiga emulators to make changes much faster than real hardware and afterwards write the modified image file back to a hard drive.

### Amiga emulators with vhd support

Following Amiga emulators has been tested to support .vhd image files:
- WinUAE 4.9.0: https://www.winuae.net/
- FS-UAE v3.1.66: https://fs-uae.net/

FS-UAE might require following custom option to force RDB mode by manually changing FS-UAE configuration file (replace 0 with other hard drive number if needed):
```
hard_drive_0_type = rdb
```