using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ModbusToolBox.App.ViewModels;

namespace ModbusToolBox.App.Views;

public partial class TestsView : UserControl
{
    public TestsView() => InitializeComponent();

    private TestsViewModel? Vm => DataContext as TestsViewModel;

    private void BrowseSequence(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Test sequences (*.json)|*.json|All files|*.*", Title = "Test sequence" };
        if (dialog.ShowDialog() == true && Vm is { } vm) vm.SequencePath = dialog.FileName;
    }

    private void SaveReport(object sender, RoutedEventArgs e)
    {
        if (Vm is not { Report: { } report } vm) return;
        var dialog = new SaveFileDialog
        {
            Filter = "JUnit XML (*.xml)|*.xml|HTML report (*.html)|*.html",
            FileName = $"{report.Kind}-{report.Started:yyyyMMdd-HHmmss}",
            Title = "Save report",
        };
        if (dialog.ShowDialog() == true) vm.SaveReport(dialog.FileName);
    }
}
