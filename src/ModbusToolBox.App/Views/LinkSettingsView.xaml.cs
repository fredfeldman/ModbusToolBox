using System.Windows;
using System.Windows.Controls;
using ModbusToolBox.App.ViewModels;

namespace ModbusToolBox.App.Views;

public partial class LinkSettingsView : UserControl
{
    public LinkSettingsView() => InitializeComponent();

    private void RefreshPorts(object sender, RoutedEventArgs e) => (DataContext as LinkSettingsViewModel)?.RefreshPorts();
}
