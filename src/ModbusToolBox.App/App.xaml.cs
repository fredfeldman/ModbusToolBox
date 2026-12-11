using System.Windows;
using System.Windows.Threading;
using ModbusToolBox.App.ViewModels;

namespace ModbusToolBox.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Scripting.CSharpDeviceScripts.Register();
        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(args.Exception.Message, "Modbus Tool Box", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
    }
}

/// <summary>Posts work to the WPF UI thread.</summary>
public sealed class WpfDispatcher(Dispatcher dispatcher) : IUiDispatcher
{
    public void Post(Action action) => dispatcher.BeginInvoke(action, DispatcherPriority.Background);
}
