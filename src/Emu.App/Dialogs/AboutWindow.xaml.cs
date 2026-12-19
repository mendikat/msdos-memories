using System.Reflection;
using System.Windows;

namespace Emu.App.Dialogs;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        AppNameText.Text = $"{Emu.Core.AppInfo.Name} {version?.ToString(3)}";
    }

    void Mail_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = e.Uri.AbsoluteUri, UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception) { } // sin cliente de correo
        e.Handled = true;
    }
}
