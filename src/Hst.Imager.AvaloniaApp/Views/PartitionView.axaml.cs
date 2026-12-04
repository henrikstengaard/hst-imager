using System.ComponentModel;
using System.Linq;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Hst.Imager.AvaloniaApp.ViewModels;

namespace Hst.Imager.AvaloniaApp.Views;

public partial class PartitionView : UserControl
{
    static PartitionView()
    {
        // text changed in hidden sections, like partition table and disk size when loading, isn't measured again
        // when section is shown. invalidate measure of section's descendants after section is shown and bindings
        // are updated
        IsVisibleProperty.Changed.AddClassHandler<Control>((control, _) =>
        {
            if (!control.IsVisible || control.FindAncestorOfType<PartitionView>() == null)
                return;

            Dispatcher.UIThread.Post(() =>
            {
                foreach (var descendant in control.GetVisualDescendants().OfType<Layoutable>())
                    descendant.InvalidateMeasure();
            }, DispatcherPriority.Background);
        });
    }

    private PartitionViewModel? _viewModel;

    public PartitionView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Data grid columns aren't in logical tree and can't bind to view model, so cylinder columns are shown by view
    /// when disk has a rigid disk block.
    /// </summary>
    protected override void OnDataContextChanged(System.EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_viewModel != null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = DataContext as PartitionViewModel;
        if (_viewModel != null)
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        UpdateCylinderColumns();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PartitionViewModel.ShowCylinders))
            UpdateCylinderColumns();
    }

    private void UpdateCylinderColumns()
    {
        var showCylinders = _viewModel?.ShowCylinders ?? false;
        foreach (var column in PartitionsGrid.Columns.Where(x => x.Tag is "cylinder"))
            column.IsVisible = showCylinders;
    }

    /// <summary>
    /// Cut and paste partition with keyboard shortcuts of platform and cancel cut with escape. Text boxes keep their own
    /// cut and paste.
    /// </summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (e.Handled || _viewModel == null || e.Source is TextBox)
            return;

        var hotkeys = Application.Current?.PlatformSettings?.HotkeyConfiguration;
        ICommand? command = e.Key == Key.Escape
            ? _viewModel.CancelCutCommand
            : hotkeys?.Cut.Any(x => x.Matches(e)) == true
                ? _viewModel.CutPartitionCommand
                : hotkeys?.Paste.Any(x => x.Matches(e)) == true
                    ? _viewModel.PastePartitionCommand
                    : null;
        if (command?.CanExecute(null) != true)
            return;

        command.Execute(null);
        e.Handled = true;
    }

    /// <summary>
    /// Edit partition double clicked in list view.
    /// </summary>
    private void OnPartitionsGridDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Control control || control.FindAncestorOfType<DataGridRow>(true) == null)
            return;

        ICommand? command = _viewModel?.EditPartitionCommand;
        if (command?.CanExecute(null) == true)
            command.Execute(null);
    }
}
