using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ModbusToolBox.App.ViewModels;

namespace ModbusToolBox.App.Views;

public partial class ProfileEditorView : UserControl
{
    private const string Filter = "Device profiles (*.json)|*.json|All files|*.*";

    public ProfileEditorView() => InitializeComponent();

    private ProfileEditorViewModel? Vm => DataContext as ProfileEditorViewModel;

    private void OpenFile(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = Filter, Title = "Open device profile" };
        if (dialog.ShowDialog() == true) Vm?.Open(dialog.FileName);
    }

    private bool EnsurePath()
    {
        if (Vm is not { } vm) return false;
        if (vm.FilePath is not null) return true;
        var dialog = new SaveFileDialog { Filter = Filter, Title = "Save device profile", FileName = vm.Name + ".json" };
        if (dialog.ShowDialog() != true) return false;
        vm.FilePath = dialog.FileName;
        return true;
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        if (EnsurePath()) Vm!.Save();
    }

    private void SaveAs(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var dialog = new SaveFileDialog { Filter = Filter, Title = "Save device profile as", FileName = vm.Name + ".json" };
        if (dialog.ShowDialog() == true) vm.Save(dialog.FileName);
    }

    private const string CsvFilter = "Register map CSV (*.csv)|*.csv|Text files (*.txt)|*.txt|All files|*.*";

    private const string ImportFilter = "Register maps (*.csv;*.xlsx;*.xlsm;*.txt)|*.csv;*.xlsx;*.xlsm;*.txt|CSV files (*.csv)|*.csv|Excel workbooks (*.xlsx;*.xlsm)|*.xlsx;*.xlsm|All files|*.*";

    private void ImportCsv(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = ImportFilter, Title = "Import register map" };
        if (dialog.ShowDialog() != true || Vm is not { } vm) return;
        CsvImportViewModel import;
        try { import = CsvImportViewModel.FromFile(dialog.FileName); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or FormatException)
        {
            vm.Status = $"Can't read {dialog.FileName}: {ex.Message}";
            return;
        }
        var window = new CsvImportWindow(import) { Owner = Window.GetWindow(this) };
        if (window.ShowDialog() == true && import.Result is { } result) vm.ImportPoints(result, import.FileName);
    }

    private void ExportCsv(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var dialog = new SaveFileDialog { Filter = CsvFilter, Title = "Export register map CSV", FileName = vm.Name + ".csv" };
        if (dialog.ShowDialog() == true) vm.ExportCsv(dialog.FileName);
    }

    private void Emulate(object sender, RoutedEventArgs e)
    {
        if (EnsurePath()) Vm!.EmulateCommand.Execute(null);
    }
}
