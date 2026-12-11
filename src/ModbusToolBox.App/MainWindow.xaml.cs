using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using ModbusToolBox.App.ViewModels;

namespace ModbusToolBox.App;

public partial class MainWindow : Window
{
    private const string ProjectFilter = "Modbus Tool Box projects (*.mbtb.json)|*.mbtb.json|JSON files (*.json)|*.json|All files|*.*";

    public static readonly RoutedCommand OpenCommand = new();
    public static readonly RoutedCommand SaveCommand = new();

    private readonly MainViewModel _vm;
    private bool _closing;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel(new WpfDispatcher(Dispatcher));
        DataContext = _vm;
        _vm.Emulation.AllowScript = _vm.Simulator.AllowScript = AskScript;
        // mbtb-app.exe project.mbtb.json opens the project.
        if (Environment.GetCommandLineArgs() is [_, var path, ..] && System.IO.File.Exists(path))
            Loaded += async (_, _) => await _vm.OpenProjectAsync(path);
    }

    /// <summary>A profile's C# script runs in-process with the person's permissions, so they decide (PLAN.md §3.3).</summary>
    private bool AskScript(string path) =>
        MessageBox.Show(this,
            $"The device profile runs this C# script:{Environment.NewLine}{Environment.NewLine}{path}{Environment.NewLine}{Environment.NewLine}" +
            "A script runs inside Modbus Tool Box with your permissions and can do anything you can. " +
            "Only allow scripts you wrote or have read, never ones from files you were sent." + Environment.NewLine + Environment.NewLine +
            "Run it (and allow it again until the app is closed)?",
            "Run a profile script?", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    /// <summary>The product version, e.g. "1.0.0".</summary>
    public static string AppVersion => MainViewModel.AppVersion;

    private async void NewProject(object sender, RoutedEventArgs e) => await _vm.NewProjectAsync();

    private async void OpenProject(object sender, ExecutedRoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = ProjectFilter, Title = "Open project" };
        if (dialog.ShowDialog(this) == true) await _vm.OpenProjectAsync(dialog.FileName);
    }

    private void SaveProject(object sender, ExecutedRoutedEventArgs e)
    {
        if (_vm.ProjectPath is { } path) _vm.SaveProject(path);
        else SaveProjectAs(sender, e);
    }

    private void SaveProjectAs(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Filter = ProjectFilter,
            Title = "Save project",
            FileName = _vm.ProjectPath is { } p ? System.IO.Path.GetFileName(p) : "project.mbtb.json",
        };
        if (dialog.ShowDialog(this) == true) _vm.SaveProject(dialog.FileName);
    }

    private void Exit(object sender, RoutedEventArgs e) => Close();

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_closing) return;
        // Stop polling and close ports/listeners before the window goes away.
        e.Cancel = true;
        _closing = true;
        try
        {
            await _vm.DisposeAsync();
        }
        catch (Exception)
        {
            // A port or listener that fails while closing mustn't keep the window open or crash the app.
        }
        finally
        {
            // Close again once this close has finished: when nothing was open, DisposeAsync completes synchronously
            // and calling Close() inside OnClosing throws ("…while a Window is closing").
            _ = Dispatcher.BeginInvoke(Close);
        }
    }
}
