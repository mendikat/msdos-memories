using Emu.Hardware.Serial;

namespace Emu.Machine.Serial;

/// <summary>
/// Cable null-modem por la red: une el puerto serie con el de otro emulador (este o DOSBox, con «nullmodem») por TCP,
/// para jugar a dos con los juegos que usan el puerto serie directamente. Un lado escucha en un puerto y el otro se
/// conecta a él; si se corta, se vuelve a intentar cada pocos segundos. Mientras hay conexión, el otro extremo «tiene
/// el cable puesto»: DSR, CTS y DCD activos.
/// </summary>
public sealed class NullModemLink : ISerialPeer, IDisposable
{
    const double RetryMs = 5000;

    [NonSerialized] TcpLink? _link;
    [NonSerialized] TcpAcceptor? _acceptor;
    double _retryAt;

    /// <summary>Escucha en <paramref name="listenPort"/>, o se conecta a <paramref name="host"/>:<paramref name="port"/>.</summary>
    public NullModemLink(int? listenPort, string? host, int port)
    {
        ListenPort = listenPort;
        Host = host;
        Port = port;
    }

    public int? ListenPort { get; }
    public string? Host { get; }
    public int Port { get; }

    /// <summary>Último problema (para la interfaz); null si va bien.</summary>
    public string? Problem { get; private set; }

    public bool Connected => _link is { IsConnected: true };

    public byte ModemStatus => Connected ? (byte)0xB0 : (byte)0x10;

    public void SetModemControl(bool dtr, bool rts) { }

    public void Transmit(byte value)
    {
        if (Connected) _link!.Send(value);
    }

    public bool TryReceive(out byte value)
    {
        if (_link is { } link && link.TryRead(out value)) return true;
        value = 0;
        return false;
    }

    public void Poll(double nowMs)
    {
        if (_link is { } link)
        {
            link.Poll();
            if (!link.IsClosed) return;
            Problem = link.Error is { } error ? T($"no se pudo conectar con {Host}:{Port}: {error}") : T("conexión cerrada");
            link.Dispose();
            _link = null;
            _retryAt = nowMs + RetryMs;
        }

        if (ListenPort is { } listen)
        {
            if (_acceptor is null && nowMs >= _retryAt)
            {
                try { _acceptor = new TcpAcceptor(listen); Problem = null; }
                catch (System.Net.Sockets.SocketException ex)
                {
                    Problem = T($"no se pudo escuchar en el puerto {listen}: {ex.Message}");
                    _retryAt = nowMs + RetryMs;
                }
            }
            if (_acceptor?.TryAccept() is { } accepted)
            {
                _link = accepted;
                Problem = null;
            }
        }
        else if (Host != null && nowMs >= _retryAt)
        {
            _link = TcpLink.Connect(Host, Port);
            _retryAt = nowMs + RetryMs;
        }
    }

    public void Dispose()
    {
        _link?.Dispose();
        _acceptor?.Dispose();
        _link = null;
        _acceptor = null;
    }
}
