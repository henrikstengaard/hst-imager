using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using Avalonia.Media;
using Hst.Amiga.RigidDiskBlocks;
using Hst.Amiga.RigidDiskBlocks.Partitioning;
using Hst.Core;
using Hst.Imager.AvaloniaApp.Models;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.RdbCommands;
using Hst.Imager.Core.FileSystems;
using ReactiveUI;
using ReactiveUI.Reactive;

namespace Hst.Imager.AvaloniaApp.ViewModels;

/// <summary>
/// Partition type of new partition, which is a bios type for master boot record, a guid for guid partition table and
/// a dos type for rigid disk block.
/// </summary>
public class PartitionTypeOption : SelectOption
{
    /// <summary>
    /// Value of option to enter partition type manually.
    /// </summary>
    public const string CustomValue = "custom";

    /// <summary>
    /// File systems partitions of type can be formatted with. Empty, if partitions of type aren't formatted.
    /// </summary>
    public IReadOnlyList<string> FileSystems { get; init; } = [];

    public bool IsCustom => Value == CustomValue;
}
