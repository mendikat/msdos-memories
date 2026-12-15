using System.Net;
using System.Net.Sockets;

namespace Emu.Machine.Network;

/// <summary>
/// Servidor que reparte los paquetes IPX entre los equipos de una partida, por UDP y con el protocolo de IPXNET de
/// DOSBox: cada equipo se da de alta con un paquete al socket 2 y recibe como nodo su IP y su puerto. Tiene su propio
/// hilo, para que los demás sigan jugando aunque esta máquina esté en pausa.
/// </summary>
public sealed class IpxServer : IDisposable
{
    const int MaxClients = 64;
    static readonly long ClientTimeoutMs = (long)TimeSpan.FromMinutes(10).TotalMilliseconds;

    readonly Socket _socket;
    readonly Dictionary<IPEndPoint, long> _clients = [];
    volatile int _count;

    /// <summary>Lanza <see cref="SocketException"/> si el puerto está ocupado.</summary>
    public IpxServer(int port)
    {
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try { _socket.Bind(new IPEndPoint(IPAddress.Any, port)); }
        catch
        {
            _socket.Dispose();
            throw;
        }
        Port = ((IPEndPoint)_socket.LocalEndPoint!).Port;
        new Thread(Loop) { IsBackground = true, Name = "Servidor IPX" }.Start();
    }

    public int Port { get; }

    /// <summary>Equipos dados de alta.</summary>
    public int Clients => _count;

    void Loop()
    {
        var buffer = new byte[IpxPacket.MaxSize];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (true)
        {
            try
            {
                var from = any;
                int length = _socket.ReceiveFrom(buffer, ref from);
                if (length >= IpxPacket.HeaderSize) Route(buffer.AsSpan(0, length), (IPEndPoint)from);
            }
            // Windows avisa así de que un equipo ya no escucha, o de que ha llegado algo demasiado grande
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize or SocketError.NetworkReset) { }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return; }
        }
    }

    void Route(ReadOnlySpan<byte> packet, IPEndPoint from)
    {
        long now = Environment.TickCount64;
        foreach (var old in _clients.Where(c => now - c.Value > ClientTimeoutMs).Select(c => c.Key).ToList()) _clients.Remove(old);
        if (_clients.ContainsKey(from) || _clients.Count < MaxClients) _clients[from] = now;
        _count = _clients.Count;

        if (IpxPacket.IsRegistration(packet))
        {
            Send(IpxPacket.Acknowledge(IpxPacket.NodeOf(from)), from);
            return;
        }
        var destination = packet.Slice(IpxPacket.DestinationNode, 6);
        bool broadcast = IpxPacket.IsBroadcast(destination);
        foreach (var client in _clients.Keys)
            if (!client.Equals(from) && (broadcast || destination.SequenceEqual(IpxPacket.NodeOf(client)))) Send(packet, client);
    }

    void Send(ReadOnlySpan<byte> packet, IPEndPoint to)
    {
        try { _socket.SendTo(packet, to); }
        catch (SocketException) { } // un paquete que se pierde, como en cualquier red
    }

    public void Dispose() => _socket.Dispose();
}

/// <summary>Cabecera IPX: suma (FFFFh), longitud, saltos, tipo y las direcciones (red, nodo y socket) de destino y origen.</summary>
static class IpxPacket
{
    public const int HeaderSize = 30, MaxSize = 2048;
    public const int DestinationNode = 10, DestinationSocket = 16, SourceNode = 22, SourceSocket = 28;

    public static bool IsBroadcast(ReadOnlySpan<byte> node) => node.IndexOfAnyExcept((byte)0xFF) < 0;

    public static byte[] NodeOf(IPEndPoint endPoint) =>
        [.. endPoint.Address.MapToIPv4().GetAddressBytes(), (byte)(endPoint.Port >> 8), (byte)endPoint.Port];

    public static bool IsRegistration(ReadOnlySpan<byte> packet) =>
        packet[DestinationSocket] == 0 && packet[DestinationSocket + 1] == 2 && packet.Slice(DestinationNode, 4).IndexOfAnyExcept((byte)0) < 0;

    static byte[] ControlPacket()
    {
        var p = new byte[HeaderSize];
        p[0] = p[1] = 0xFF;
        p[3] = HeaderSize;
        p[DestinationSocket + 1] = p[SourceSocket + 1] = 2;
        return p;
    }

    public static byte[] Register() => ControlPacket();

    public static byte[] Acknowledge(byte[] node)
    {
        var p = ControlPacket();
        node.CopyTo(p, DestinationNode);
        p[21] = 1; // el servidor contesta desde la red 1
        return p;
    }
}
