using System.ComponentModel;
using System.Windows;
using ModbusToolBox.App.ViewModels;

namespace ModbusToolBox.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private bool _closing;

    public MainWindow()
    {
        InitializeComponent();
        Title = $"Modbus Tool Box {AppVersion}";
        _vm = new MainViewModel(new WpfDispatcher(Dispatcher));
        DataContext = _vm;
    }

    /// <summary>The product version, e.g. "1.0.0".</summary>
    public static string AppVersion { get; } =
        typeof(MainWindow).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            is [System.Reflection.AssemblyInformationalVersionAttribute v, ..] ? v.InformationalVersion : "?";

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
            Close();
        }
    }
}
