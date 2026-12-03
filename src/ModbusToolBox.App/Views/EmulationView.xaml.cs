using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ModbusToolBox.App.ViewModels;

namespace ModbusToolBox.App.Views;

public partial class EmulationView : UserControl
{
    public EmulationView() => InitializeComponent();

    private EmulationViewModel? Vm => DataContext as EmulationViewModel;

    private static string? Pick(string title, string filter)
    {
        var dialog = new OpenFileDialog { Filter = filter, Title = title };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    private void BrowsePlant(object sender, RoutedEventArgs e)
    {
        if (Pick("Plant file", "Plant files (*.json)|*.json|All files|*.*") is { } f && Vm is { } vm) vm.PlantPath = f;
    }

    private void BrowseProfile(object sender, RoutedEventArgs e)
    {
        if (Pick("Device profile", "Device profiles (*.json)|*.json|All files|*.*") is { } f && Vm is { } vm) vm.ProfilePath = f;
    }

    private void BrowseReplay(object sender, RoutedEventArgs e)
    {
        if (Pick("Capture to replay", "Captures (*.pcapng;*.pcap)|*.pcapng;*.pcap|All files|*.*") is { } f && Vm is { } vm) vm.ReplayPath = f;
    }
}
