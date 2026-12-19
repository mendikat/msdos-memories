using System.Net;
using System.Net.Sockets;

namespace Emu.Machine.Network;

/// <summary>Red IPX: crear la partida (con el servidor en este equipo) o unirse a la de <see cref="Host"/>.</summary>
public sealed record IpxOptions(bool Server, string? Host = null, int Port = IpxOptions.DefaultPort)
{
    /// <summary>El de DOSBox.</summary>
    public const int DefaultPort = 213;
}

/// <summary>
/// Tarjeta de red IPX de la máquina: manda y recibe los paquetes por UDP a través de un <see cref="IpxServer"/> (el de
/// este equipo, el de otro o un DOSBox). La sondea el hilo de emulación, sin bloquear nunca. Los sockets no se guardan en
/// las instantáneas: al cargarlas se vuelven a abrir y se intenta conservar el puerto, que es parte de la dirección.
/// </summary>
public sealed class IpxLink(IpxOptions options) : IDisposable
{
    const int RetryMs = 1000, MaxPackets = 256;

    [NonSerialized] IpxServer? _server;
    [NonSerialized] Socket? _socket;
    [NonSerialized] Task<IPAddress[]>? _resolving;
    [NonSerialized] EndPoint? _remote;
    [NonSerialized] byte[]? _buffer;
    [NonSerialized] bool _registered, _disposed;
    [NonSerialized] long _retryAt;
    int _localPort;

    public IpxOptions Options { get; } = options;

    /// <summary>Dirección de esta máquina (6 bytes): la que da el servidor o, mientras no conteste, una cualquiera.</summary>
    public byte[] Node { get; private set; } = [0x02, .. Guid.NewGuid().ToByteArray().AsSpan(0, 5)];

    public bool IsConnected => _registered;

    /// <summary>Puerto del servidor de este equipo (0 si no lo hay).</summary>
    public int ServerPort => _server?.Port ?? 0;

    /// <summary>Motivo por el que no hay red (null si funciona o se está conectando).</summary>
    public string? Error { get; private set; }

    /// <summary>Estado para mostrar.</summary>
    public string Status =>
        Error is { } error ? error
        : _server is { } server ? server.Clients > 1 ? T($"partida abierta con {server.Clients} equipos") : T("partida abierta, esperando a los demás")
        : _registered ? T($"conectado a {Options.Host}")
        : T($"buscando a {Options.Host}");

    /// <summary>Abre lo que falte y devuelve el siguiente paquete recibido (null si no hay).</summary>
    public byte[]? Receive()
    {
        if (_disposed) return null;
        if (!_registered && Environment.TickCount64 >= _retryAt)
        {
            _retryAt = Environment.TickCount64 + RetryMs;
            Connect();
        }
        if (_socket is not { } socket) return null;
        _buffer ??= new byte[IpxPacket.MaxSize];
        for (int i = 0; i < MaxPackets; i++)
        {
            try
            {
                if (socket.Available == 0) return null;
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int length = socket.ReceiveFrom(_buffer, ref from);
                if (length < IpxPacket.HeaderSize || !from.Equals(_remote)) continue;
                if (!_registered)
                {
                    // La respuesta al alta trae nuestra dirección
                    if (_buffer[IpxPacket.DestinationSocket] != 0 || _buffer[IpxPacket.DestinationSocket + 1] != 2) continue;
                    Node = _buffer.AsSpan(IpxPacket.DestinationNode, 6).ToArray();
                    _registered = true;
                    Error = null;
                    continue;
                }
                return _buffer.AsSpan(0, length).ToArray();
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset) { } // aún no hay nadie en ese puerto
            catch (SocketException) { return null; }
        }
        return null;
    }

    public void Send(ReadOnlySpan<byte> packet)
    {
        if (!_registered) return;
        Transmit(packet);
    }

    void Transmit(ReadOnlySpan<byte> packet)
    {
        try { _socket?.SendTo(packet, _remote!); }
        catch (SocketException) { }
    }

    /// <summary>Un paso de la conexión: servidor propio, nombre del otro equipo, socket y petición de alta.</summary>
    void Connect()
    {
        try
        {
            if (Options.Server) _server ??= new IpxServer(Options.Port);
            if (_remote is null)
            {
                if (Options.Server) _remote = new IPEndPoint(IPAddress.Loopback, _server!.Port);
                else
                {
                    _resolving ??= Dns.GetHostAddressesAsync(Options.Host ?? "", AddressFamily.InterNetwork);
                    if (!_resolving.IsCompleted) return;
                    var task = _resolving;
                    _resolving = null;
                    if (!task.IsCompletedSuccessfully || task.Result.Length == 0)
                    {
                        _ = task.Exception; // se da por vista
                        Error = T($"no se encuentra el equipo {Options.Host}");
                        return;
                    }
                    Error = null;
                    _remote = new IPEndPoint(task.Result[0], Options.Port);
                }
            }
            _socket ??= OpenSocket();
            Transmit(IpxPacket.Register());
        }
        catch (SocketException ex)
        {
            Error = ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied
                ? T($"el puerto UDP {Options.Port} está ocupado") : ex.Message;
        }
    }

    Socket OpenSocket()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var address = Options.Server ? IPAddress.Loopback : IPAddress.Any;
        try { socket.Bind(new IPEndPoint(address, _localPort)); }
        catch (SocketException) when (_localPort != 0) { socket.Bind(new IPEndPoint(address, 0)); }
        _localPort = ((IPEndPoint)socket.LocalEndPoint!).Port;
        return socket;
    }

    public void Dispose()
    {
        _disposed = true;
        _registered = false;
        _socket?.Dispose();
        _socket = null;
        _server?.Dispose();
        _server = null;
    }
}
