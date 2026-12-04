# Hst Imager Core

Hst Imager Core is the library used by Hst Imager for reading and writing disk images and physical drives with focus on Amiga disks.

Features:
- Read, write, convert, compare and optimize disk images and physical drives.
- Initialize and change Master Boot Record, Guid Partition Table and Rigid Disk Block partition tables.
- Format partitions with Amiga and PC file systems.
- List, copy, move and delete files in disk images, adf, iso, zip, lha and lzx files and local directories.
- Support for UAE metadata with Amiga names, protection bits, comments and dates.

## Usage

Operations are commands with an `Execute` method, which returns a result. Example of copying an adf file to a partition in a disk image:

```csharp
using Hst.Imager.Core.Commands;
using Microsoft.Extensions.Logging.Abstractions;

using var commandHelper = new CommandHelper(new NullLogger<ICommandHelper>(), false);

var command = new FsCopyCommand(new NullLogger<FsCopyCommand>(), commandHelper, [],
    "workbench.adf/*", "disk.hdf/rdb/dh0", recursive: true, skipAttributes: false, quiet: true);

var result = await command.Execute(CancellationToken.None);
if (result.IsFaulted)
{
    Console.WriteLine(result.Error);
}
```
