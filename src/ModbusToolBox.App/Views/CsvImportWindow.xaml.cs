using System.Windows;
using ModbusToolBox.App.ViewModels;

namespace ModbusToolBox.App.Views;

/// <summary>Column choices and a preview for importing a register map CSV.</summary>
public partial class CsvImportWindow : Window
{
    public CsvImportWindow(CsvImportViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
    }

    private void Import(object sender, RoutedEventArgs e) => DialogResult = true;
}
