using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using Emu.Config;

namespace Emu.App.Dialogs;

/// <summary>Red IPX: abrir una partida en este equipo o unirse a la de otro.</summary>
public partial class NetworkDialog : Window
{
    bool _loaded;

    public NetworkDialog(NetworkConfig current)
    {
        InitializeComponent();
        (current.Mode switch
        {
            NetworkMode.Host => HostRadio,
            NetworkMode.Join => JoinRadio,
            _ => OffRadio,
        }).IsChecked = true;
        HostBox.Text = current.Host ?? "";
        PortBox.Text = current.Port.ToString();
        var addresses = LocalAddresses();
        AddressText.Text = addresses.Count == 0 ? T("Este equipo no está conectado a ninguna red.")
            : T($"Los demás se unen a {string.Join(T(" o "), addresses)}");
        _loaded = true;
        Update();
    }

    public NetworkConfig Result { get; private set; } = new();

    /// <summary>Direcciones IPv4 de este equipo en las redes con salida (las demás suelen ser de máquinas virtuales).</summary>
    static List<string> LocalAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(n => n.GetIPProperties())
                .Where(p => p.GatewayAddresses.Count > 0)
                .SelectMany(p => p.UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString()).Distinct().ToList();
        }
        catch (NetworkInformationException) { return []; }
    }

    void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (_loaded) Update();
    }

    void Update()
    {
        HostBox.IsEnabled = JoinRadio.IsChecked == true;
        PortBox.IsEnabled = OffRadio.IsChecked != true;
    }

    void Ok_Click(object sender, RoutedEventArgs e)
    {
        var result = new NetworkConfig
        {
            Mode = HostRadio.IsChecked == true ? NetworkMode.Host : JoinRadio.IsChecked == true ? NetworkMode.Join : NetworkMode.Off,
            Host = HostBox.Text.Trim() is { Length: > 0 } host ? host : null,
            Port = int.TryParse(PortBox.Text.Trim(), out int port) ? port : 0,
        };
        string? error = result.Mode == NetworkMode.Join && result.Host is null ? T("Escribe el nombre o la IP del equipo que ha abierto la partida.")
            : result.Port is < 1 or > 65535 ? T("El puerto UDP debe ser un número de 1 a 65535.") : null;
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
