using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ModbusToolBox.App.ViewModels;

namespace ModbusToolBox.App.Views;

public partial class SimulatorView : UserControl
{
    public SimulatorView() => InitializeComponent();

    private void BrowseProfile(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Device profiles (*.json)|*.json|All files|*.*", Title = "Device profile" };
        if (dialog.ShowDialog() == true && DataContext is SimulatorViewModel vm) vm.ProfilePath = dialog.FileName;
    }
}
