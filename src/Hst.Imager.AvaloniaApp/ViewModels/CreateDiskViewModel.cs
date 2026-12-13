using System.Reactive;
using System.Threading.Tasks;
using Hst.Imager.AvaloniaApp.Services;
using ReactiveUI;
using ReactiveUI.Reactive;

namespace Hst.Imager.AvaloniaApp.ViewModels;

public class CreateDiskViewModel : ViewModelBase
{
    private readonly IImagingService _imagingService;
    private readonly IDialogService _dialogService;
    private readonly INavigationService _navigationService;

    private decimal _size = 16m;
    private string _sizeUnit = "GB";
    private bool _compatibleSize = true;
    private string _errorMessage = string.Empty;
    private bool _hasError;

    public static readonly string[] SizeUnits = ["GB", "MB", "KB", "Bytes"];

    public CreateDiskViewModel(IMediaService mediaService, IImagingService imagingService, IDialogService dialogService,
        INavigationService navigationService, ProgressViewModel progress)
    {
        _imagingService = imagingService;
        _dialogService = dialogService;
        _navigationService = navigationService;

        Progress = progress;

        Destination = new MediaSelectionViewModel(mediaService, dialogService, new MediaSelectionOptions
        {
            Title = "Disk",
            SaveImageFile = true,
            BrowseTitle = "Select image file to create",
            FileFilters =
            [
                new FileFilterItem { Name = "Hard disk image files", Extensions = ["img", "hdf", "vhd"] },
                new FileFilterItem { Name = "All files", Extensions = ["*"] }
            ],
            LoadMedia = false
        });

        ResetCommand = ReactiveCommand.Create(() => _navigationService.NavigateTo("CreateDisk"),
            this.WhenAnyValue(x => x.Progress.IsRunning, running => !running));
        StartCreateDiskCommand = ReactiveCommand.CreateFromTask(StartCreateDiskAsync,
            this.WhenAnyValue(x => x.Destination.IsSelected, x => x.Size, x => x.Progress.IsRunning,
                (selected, size, running) => selected && size > 0 && !running));
    }

    public ProgressViewModel Progress { get; }

    public MediaSelectionViewModel Destination { get; }

    public decimal Size
    {
        get => _size;
        set => this.RaiseAndSetIfChanged(ref _size, value);
    }

    public string SizeUnit
    {
        get => _sizeUnit;
        set => this.RaiseAndSetIfChanged(ref _sizeUnit, value);
    }

    public bool CompatibleSize
    {
        get => _compatibleSize;
        set => this.RaiseAndSetIfChanged(ref _compatibleSize, value);
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        set => this.RaiseAndSetIfChanged(ref _errorMessage, value);
    }

    public bool HasError
    {
        get => _hasError;
        set => this.RaiseAndSetIfChanged(ref _hasError, value);
    }

    public ReactiveCommand<Unit, Unit> StartCreateDiskCommand { get; }
    public ReactiveCommand<Unit, Unit> ResetCommand { get; }

    private long SizeInBytes => MediaOptions.ToBytes(_size, _sizeUnit);


    private async Task StartCreateDiskAsync()
    {
        if (!await _dialogService.ShowConfirmDialogAsync("Create",
                $"Do you want to create disk image file '{Destination.Path}' with size '{Size} {SizeUnit.ToUpperInvariant()}'?"))
            return;

        var path = Destination.Path!;
        var size = SizeInBytes;
        var compatibleSize = CompatibleSize;
        await Progress.RunAsync($"Creating {Size} {SizeUnit} disk image '{path}'", (progress, token) =>
            _imagingService.CreateDiskAsync(path, size, compatibleSize, progress, token));
    }
}
