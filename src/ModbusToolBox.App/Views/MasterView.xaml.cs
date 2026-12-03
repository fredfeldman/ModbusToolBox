using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ModbusToolBox.App.ViewModels;

namespace ModbusToolBox.App.Views;

public partial class MasterView : UserControl
{
    public MasterView() => InitializeComponent();

    private void BrowseTagProfile(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MasterViewModel vm) return;
        var dialog = new OpenFileDialog { Filter = "Device profiles (*.json)|*.json|All files|*.*", Title = "Profile to use as the tag map" };
        if (dialog.ShowDialog() != true) return;
        vm.TagProfile = dialog.FileName;
        vm.LoadTagMap();
    }
}
