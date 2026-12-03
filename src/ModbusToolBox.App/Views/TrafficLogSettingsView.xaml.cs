using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ModbusToolBox.App.ViewModels;

namespace ModbusToolBox.App.Views;

public partial class TrafficLogSettingsView : UserControl
{
    public TrafficLogSettingsView() => InitializeComponent();

    private void BrowseFolder(object sender, RoutedEventArgs e)
    {
        if (DataContext is not TrafficLogSettingsViewModel vm) return;
        var dialog = new OpenFolderDialog { Title = "Folder for the traffic log" };
        if (System.IO.Directory.Exists(vm.Folder)) dialog.InitialDirectory = vm.Folder;
        if (dialog.ShowDialog() == true) vm.Folder = dialog.FolderName;
    }
}
