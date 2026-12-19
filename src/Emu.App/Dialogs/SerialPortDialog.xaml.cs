using System.Windows;
using Emu.Config;

namespace Emu.App.Dialogs;

/// <summary>Qué hay conectado a un puerto serie (COM1 o COM2) y, para el módem y el null-modem, sus puertos TCP.</summary>
public partial class SerialPortDialog : Window
{
    bool _loaded;

    public SerialPortDialog(string name, SerialPortConfig current)
    {
        InitializeComponent();
        Title = T($"Puerto serie {name}");
        HeaderText.Text = T($"Qué hay conectado a {name}");
        (current.Mode switch
        {
            SerialMode.None => NoneRadio,
            SerialMode.Mouse => MouseRadio,
            SerialMode.Modem => ModemRadio,
            SerialMode.NullModem => NullModemRadio,
            _ => EmptyRadio,
        }).IsChecked = true;
        if (current.ListenPort is { } listen)
        {
            ModemPortBox.Text = ListenPortBox.Text = listen.ToString();
            ModemListenBox.IsChecked = true;
        }
        HostBox.Text = current.Host ?? "";
        PortBox.Text = current.Port.ToString();
        (current.Mode == SerialMode.NullModem && current.ListenPort is null ? ConnectRadio : ListenRadio).IsChecked = true;
        _loaded = true;
        Update();
    }

    public SerialPortConfig Result { get; private set; } = new();

    void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (_loaded) Update();
    }

    void Update()
    {
        ModemPanel.IsEnabled = ModemRadio.IsChecked == true;
        ModemPortBox.IsEnabled = ModemListenBox.IsChecked == true;
        NullModemPanel.IsEnabled = NullModemRadio.IsChecked == true;
        ListenPortBox.IsEnabled = ListenRadio.IsChecked == true;
        HostBox.IsEnabled = PortBox.IsEnabled = ConnectRadio.IsChecked == true;
    }

    static int? ParsePort(string text) => int.TryParse(text.Trim(), out int port) && port is > 0 and < 65536 ? port : null;

    void Ok_Click(object sender, RoutedEventArgs e)
    {
        string? error = null;
        var result = new SerialPortConfig();
        if (NoneRadio.IsChecked == true) result.Mode = SerialMode.None;
        else if (MouseRadio.IsChecked == true) result.Mode = SerialMode.Mouse;
        else if (ModemRadio.IsChecked == true)
        {
            result.Mode = SerialMode.Modem;
            if (ModemListenBox.IsChecked == true)
            {
                result.ListenPort = ParsePort(ModemPortBox.Text);
                if (result.ListenPort is null) error = T("El puerto TCP debe ser un número de 1 a 65535.");
            }
        }
        else if (NullModemRadio.IsChecked == true)
        {
            result.Mode = SerialMode.NullModem;
            if (ListenRadio.IsChecked == true)
            {
                result.ListenPort = ParsePort(ListenPortBox.Text);
                if (result.ListenPort is null) error = T("El puerto TCP debe ser un número de 1 a 65535.");
            }
            else
            {
                result.Host = HostBox.Text.Trim();
                result.Port = ParsePort(PortBox.Text) ?? 0;
                if (result.Host.Length == 0) error = T("Escribe el nombre o la IP del otro equipo.");
                else if (result.Port == 0) error = T("El puerto TCP debe ser un número de 1 a 65535.");
            }
        }
        else result.Mode = SerialMode.Empty;

        if (error != null)
        {
            ErrorText.Text = error;
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        Result = result;
        DialogResult = true;
    }
}
