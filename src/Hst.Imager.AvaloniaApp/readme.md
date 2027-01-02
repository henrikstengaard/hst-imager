# Hst Imager Gui

[<img src="../../assets/hst-imager-gui.png" width="75%" alt="Hst Imager Gui" />](../../assets/hst-imager-gui.png)

Gui version of Hst Imager to read and write disk images to and from physical drives.

This tool can be used to create new disk images or create images of physical drives like hard disks, SSD, CF- and MicroSD-cards for backup and/or modification and then write them to physical drives.

> **Warning**
> Hst Imager has been tested extensively regarding it's raw disk access.
> However it's highly recommended to make a backup of your physical drive or image file, so your working with a copy in case Hst Imager might corrupt it.
> **YOU HAVE BEEN WARNED NOW!**

> **Warning**
> Hst Imager filters out fixed disks by default, so only removable and USB attached physical drives are accessible. All physical drives can be accessed by enabling "Show all physical drives" in settings. Be very sure to select the correct physical drive. Otherwise Hst Imager might destroy your disk and it's file system.
> Raw disk access requires administrator privileges, see [Administrator privileges](#administrator-privileges).

## Features

Hst Imager gui comes with following features:
- List physical drives.
- Read information from physical drive or image file.
- Read physical drive to image file.
- Write image file to physical drive.
- Transfer from one image file to another, including converting between .img/.hdf and .vhd.
- Compare physical drives and image files.
- Create .img/.hdf and .vhd disk image file.
- Optimize image file size.
- Format physical drive or image file.
- Initialize, partition and format physical drive or image file.
- Scan and repair partition tables and file systems and salvage files.

## Supported operating systems

Hst Imager supports following operating systems:
- Windows
- macOS
- Linux

## Installation

To install Hst Imager, here's an overview of operating systems, architecture and which asset to download from [releases](https://github.com/henrikstengaard/hst-imager/releases). Names of assets start with the release version:
| Operating System | Architecture | Asset | Description |
|---|---|---|---|
| Windows | 64-bit | gui_windows_x64_setup.exe | Setup version of Hst Imager. |
| Windows | 64-bit | gui_windows_x64_portable.zip | Portable version of Hst Imager without setup. |
| Windows | ARM 64-bit | gui_windows_arm64_setup.exe | Setup version of Hst Imager for ARM 64-bit. |
| Windows | ARM 64-bit | gui_windows_arm64_portable.zip | Portable version of Hst Imager without setup for ARM 64-bit. |
| macOS | M1+ 64-bit | gui_macos_arm64.dmg | Apple Disk Image file version of Hst Imager for Mac with M1+ CPU's. |
| macOS | Intel 64-bit | gui_macos_x64.dmg | Apple Disk Image file version of Hst Imager for Mac with Intel CPU's. |
| Linux | 64-bit | gui_linux_x64.AppImage | AppImage click-to-run version of Hst Imager for 64-bit Linux distros. |
| Linux | ARM 64-bit | gui_linux_arm64.AppImage | AppImage click-to-run version of Hst Imager for ARM 64-bit Linux distros. |

### Windows

Install Hst Imager for Windows with following steps:

1. Download Hst Imager Windows setup .exe from [releases](https://github.com/henrikstengaard/hst-imager/releases).
2. Double-click downloaded Hst Imager setup .exe in Windows Explorer.

A portable version is also available for Windows, which can be started without installing Hst Imager. Extract the downloaded portable .zip and double-click `hst-imager.gui.exe`.

### macOS

Install Hst Imager for macOS with following steps:

1. Download Hst Imager macOS .dmg from [releases](https://github.com/henrikstengaard/hst-imager/releases).
2. Double-click downloaded Hst Imager macOS .dmg in Finder, Downloads.
3. Drag Hst Imager to Applications.
4. Double-click Hst Imager in Applications to start Hst Imager.

### Linux

Start Hst Imager for Linux with following steps:

1. Download Hst Imager Linux .AppImage from [releases](https://github.com/henrikstengaard/hst-imager/releases).
2. Open Terminal in the directory with the downloaded .AppImage.
3. Type `chmod +x *_gui_linux_*.AppImage` and press enter to make it executable.
4. Double-click the .AppImage or start it from Terminal.

## Administrator privileges

Hst Imager starts without administrator privileges allowing it to be used for image files.

Physical drives are only listed and accessible, when Hst Imager is running with administrator privileges. Click "Run as Administrator" in the menu to restart Hst Imager with administrator privileges.

Enable "Start as administrator" in settings to always start Hst Imager with administrator privileges.

## Format physical drive or image file

Formats physical drive or image file with Master Boot Record, Guid Partition Table, Rigid Disk Block or PiStorm RDB and adds partitions, which are formatted and ready to use.

Formatting erases the first 10MB before initializing Master Boot Record, Guid Partition Table or Rigid Disk Block partition table.

For Master Boot Record and Guid Partition Table, one partition is added with size of physical drive or image file and formatted with file system FAT32, exFAT or NTFS.

For Rigid Disk Block, Professional File System (PDS\3 and PFS\3), Fast File System (DOS\3 and DOS\7) and Smart File System (SFS\0) are supported.
Professional File System `pfs3aio` and Smart File System are downloaded from aminet.net by default.
Uncheck "Download pfs3aio from aminet.net" or "Download SmartFilesystem from aminet.net" to select other file system file.

When partitioning, a `Workbench` partition is added first and `Work` partitions are added for the remaining disk space. Partitions are added with size up to "Max partition size" selected in advanced.
- Check "Create Workbench partition size for Kickstart v3.1 or lower within first 4GB" in advanced to change size of the `Workbench` partition to 1GB to support Amiga's that can't access disks larger than 4GB at boot time.
- If Fast File System is used and it's version doesn't support large partitions, max partition size is changed to 2GB and the `Workbench` partition for Kickstart v3.1 or lower is changed to 500MB.
- If Fast File System is used and it's version doesn't support DOS\7 long filenames then it's changed to DOS\3.

File system file for formatting Rigid Disk Block supports .lha, .iso, .adf and file system files like `pfs3aio` and `FastFileSystem`.
- If an .adf or .lha file is selected, then Hst Imager will use the highest version of any file system files found in the .adf or .lha file.
- If an .iso file is selected, then Hst Imager will use the highest version of any file system files found in the .iso including file system files from any .adf file found within the .iso file.

For PiStorm (Master Boot Record), the disk is initialized with Master Boot Record, one partition of size 1GB is added for boot and a second partition is added with type `0x76` formatted same way as Rigid Disk Block is formatted described above.

For PiStorm (Guid Partition Table), the disk is initialized with Guid Partition Table, one partition of size 1GB is added for boot and a second partition is added with type `3F82EEBC-87C9-4097-8165-89D6540557C0` formatted same way as Rigid Disk Block is formatted described above.
