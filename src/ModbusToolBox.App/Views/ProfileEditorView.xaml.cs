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

    private void ImportCsv(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = CsvFilter, Title = "Import register map CSV" };
        if (dialog.ShowDialog() != true || Vm is not { } vm) return;
        var oneBased = MessageBox.Show(Window.GetWindow(this)!,
            "Are the addresses register numbers counted from 1 (as many manuals list them)?\n\nYes: address = number − 1.  No: 0-based protocol addresses.\n" +
            "(Modicon references such as 40001 without a table column are recognised either way.)",
            "Import register map", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        vm.ImportCsv(dialog.FileName, oneBased);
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
