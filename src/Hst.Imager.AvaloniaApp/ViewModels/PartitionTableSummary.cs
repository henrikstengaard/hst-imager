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
/// Partition table of disk listed with its size and color used to show partitions belonging to it.
/// </summary>
public class PartitionTableSummary
{
    public string Name { get; init; } = string.Empty;
    public string Abbreviation { get; init; } = string.Empty;
    public string SizeText { get; init; } = string.Empty;
    public string Color { get; init; } = string.Empty;
    public IBrush ColorBrush => new SolidColorBrush(Avalonia.Media.Color.Parse(Color));
    public bool HasAbbreviation => !string.IsNullOrEmpty(Abbreviation);
}
