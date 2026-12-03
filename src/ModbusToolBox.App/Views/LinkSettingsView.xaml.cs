using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ModbusToolBox.App.ViewModels;

namespace ModbusToolBox.App.Views;

public partial class LinkSettingsView : UserControl
{
    public LinkSettingsView() => InitializeComponent();

    private LinkSettingsViewModel? Model => DataContext as LinkSettingsViewModel;

    private void RefreshPorts(object sender, RoutedEventArgs e) => Model?.RefreshPorts();

    private void BrowseCertificate(object sender, RoutedEventArgs e)
    {
        if (Model is { } m && Pick("Certificate with private key", "Certificates (*.pfx;*.p12;*.pem)|*.pfx;*.p12;*.pem|All files (*.*)|*.*") is { } path)
            m.CertificatePath = path;
    }

    private void BrowseKey(object sender, RoutedEventArgs e)
    {
        if (Model is { } m && Pick("PEM private key", "Private keys (*.key;*.pem)|*.key;*.pem|All files (*.*)|*.*") is { } path)
            m.KeyPath = path;
    }

    private void BrowseCa(object sender, RoutedEventArgs e)
    {
        if (Model is { } m && Pick("Trusted CA certificate", "Certificates (*.pem;*.crt;*.cer;*.der;*.pfx)|*.pem;*.crt;*.cer;*.der;*.pfx|All files (*.*)|*.*") is { } path)
            m.CaPath = path;
    }

    private void CertPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (Model is { } m) m.CertificatePassword = CertPassword.Password;
    }

    private static string? Pick(string title, string filter)
    {
        var dialog = new OpenFileDialog { Title = title, Filter = filter };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }
}
