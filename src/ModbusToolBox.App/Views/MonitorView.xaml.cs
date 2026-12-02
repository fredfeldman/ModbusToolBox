using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ModbusToolBox.App.ViewModels;

namespace ModbusToolBox.App.Views;

public partial class MonitorView : UserControl
{
    private MonitorViewModel? _vm;

    public MonitorView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_vm is not null) _vm.RowsAppended -= ScrollToEnd;
            _vm = DataContext as MonitorViewModel;
            if (_vm is not null) _vm.RowsAppended += ScrollToEnd;
        };
    }

    private void ScrollToEnd()
    {
        if (_vm is { AutoScroll: true, Rows.Count: > 0 } vm) RecordsGrid.ScrollIntoView(vm.Rows[^1]);
    }

    private async void BrowseCapture(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Captures (*.pcapng;*.pcap;*.cap)|*.pcapng;*.pcap;*.cap|All files|*.*",
            Title = "Open capture",
        };
        if (dialog.ShowDialog() == true && _vm is not null) await _vm.OpenFileAsync(dialog.FileName);
    }

    private void SaveRecords(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Filter = "Wireshark capture (*.pcapng)|*.pcapng|CSV for spreadsheets (*.csv)|*.csv|JSON lines (*.jsonl)|*.jsonl",
            FileName = $"modbus-{DateTime.Now:yyyyMMdd-HHmmss}",
            Title = "Save traffic",
        };
        if (dialog.ShowDialog() == true) _vm?.Save(dialog.FileName);
    }
}
