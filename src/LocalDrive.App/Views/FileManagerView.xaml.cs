using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LocalDrive.App.ViewModels;
using LocalDrive.Core.Models;

namespace LocalDrive.App.Views;

public partial class FileManagerView : UserControl
{
    public FileManagerView()
    {
        InitializeComponent();
    }

    private void FileManagerView_OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void FileManagerView_OnDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0 &&
            DataContext is FileManagerViewModel vm)
        {
            await vm.UploadLocalPathsAsync(files);
        }
    }

    private async void FilesGrid_OnMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is FileManagerViewModel vm && vm.SelectedItem is CloudFileItem item)
        {
            await vm.OpenOrEnterAsync(item);
        }
    }
}
