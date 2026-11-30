using System.Windows;
using System.Windows.Input;
using JustDownIt.Desktop.Interop;
using JustDownIt.Desktop.ViewModels;

namespace JustDownIt.Desktop.Views;

public partial class DropZoneWindow : Window
{
    private readonly DropZoneViewModel _viewModel;

    public DropZoneWindow(DropZoneViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        SourceInitialized += (_, _) => Win32WindowHelper.ApplyToolWindowNoActivate(this);
        Drop += OnUrlDrop;
    }

    private void OnBorderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void OnUrlDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.UnicodeText))
        {
            _viewModel.HandleDroppedText(e.Data.GetData(DataFormats.UnicodeText) as string);
        }
        else if (e.Data.GetDataPresent(DataFormats.Text))
        {
            _viewModel.HandleDroppedText(e.Data.GetData(DataFormats.Text) as string);
        }
    }
}
