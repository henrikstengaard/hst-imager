using System.Collections.Generic;
using System.Reactive;
using Hst.Imager.AvaloniaApp.Services;
using ReactiveUI;
using ReactiveUI.Reactive;

namespace Hst.Imager.AvaloniaApp.ViewModels;

public class StartAction
{
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Page { get; set; } = string.Empty;
    public string Icon { get; set; } = string.Empty;
}

public class StartViewModel : ViewModelBase
{
    public StartViewModel(INavigationService navigationService)
    {
        NavigateCommand = ReactiveCommand.Create<string>(navigationService.NavigateTo);
    }

    public ReactiveCommand<string, Unit> NavigateCommand { get; }

    public List<StartAction> Actions { get; } =
    [
        new() { Title = "Read", Description = "Read a physical disk or part of to an image file.", Page = "Read", Icon = "fa-file-import" },
        new() { Title = "Write", Description = "Write an image file or part of to a physical disk.", Page = "Write", Icon = "fa-file-export" },
        new() { Title = "Info", Description = "Display information about an image file or a physical disk.", Page = "Info", Icon = "fa-info" },
        new() { Title = "Transfer", Description = "Transfer converts, imports or exports from an image file or part of to another.", Page = "Transfer", Icon = "fa-exchange-alt" },
        new() { Title = "Compare", Description = "Compare image files and physical disks byte by byte.", Page = "Compare", Icon = "fa-check" },
        new() { Title = "Create", Description = "Create a disk image file.", Page = "CreateDisk", Icon = "fa-plus" },
        new() { Title = "Optimize", Description = "Optimize an image file size.", Page = "Optimize", Icon = "fa-compress" },
        new() { Title = "Format", Description = "Format a physical disk or an image file.", Page = "Format", Icon = "fa-broom" },
        new() { Title = "Partition", Description = "Initialize, partition and format a physical disk or an image file.", Page = "Partition", Icon = "fa-table-columns" },
        new() { Title = "Recovery", Description = "Scan and repair partition tables, Amiga, FAT32, NTFS, exFAT and ext file systems and salvage files.", Page = "Recovery", Icon = "fa-kit-medical" }
    ];
}
