using System.Net.Sockets;

namespace Emu.Machine.Serial;

/// <summary>
/// Conexión TCP para los puertos serie, sin hilos propios ni llamadas que bloqueen: el hilo de emulación la sondea
/// (<see cref="Poll"/>) al ritmo del puerto. La conexión saliente se hace en segundo plano y se comprueba en cada sondeo.
/// </summary>
public sealed class TcpLink : IDisposable
{
    readonly Queue<byte> _in = new(), _out = new();
    readonly byte[] _buffer = new byte[4096];
    Socket? _socket;
    Task<Socket>? _connecting;

    TcpLink() { }

    /// <summary>Empieza a conectar con <paramref name="host"/>:<paramref name="port"/> en segundo plano.</summary>
    public static TcpLink Connect(string host, int port)
    {
        var link = new TcpLink();
        link._connecting = ConnectAsync(host, port);
        return link;
    }

    static async Task<Socket> ConnectAsync(string host, int port)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await socket.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Conexión ya aceptada por un <see cref="TcpListener"/>.</summary>
    public static TcpLink Accepted(Socket socket)
    {
        socket.NoDelay = true;
        return new TcpLink { _socket = socket };
    }

    public bool IsConnecting => _connecting != null;
    public bool IsConnected => _socket != null;

    /// <summary>La conexión ha fallado o se ha cerrado (ya no se puede usar).</summary>
    public bool IsClosed { get; private set; }

    /// <summary>Motivo del fallo al conectar (null si no ha fallado).</summary>
    public string? Error { get; private set; }

    /// <summary>Recibe lo que haya llegado y envía lo pendiente, sin esperar.</summary>
    public void Poll()
    {
        if (_connecting is { IsCompleted: true } task)
        {
            _connecting = null;
            if (task.IsCompletedSuccessfully)
            {
                _socket = task.Result;
                _socket.Blocking = false;
            }
            else
            {
                Error = task.Exception?.InnerException?.Message ?? T("tiempo agotado");
                IsClosed = true;
            }
        }
        if (_socket is not { } socket) return;
        socket.Blocking = false;
        try
        {
            if (socket.Poll(0, SelectMode.SelectRead))
            {
                int n = socket.Receive(_buffer, SocketFlags.None, out var error);
                if (error == SocketError.WouldBlock) { }
                else if (n <= 0) { Close(); return; }
                else for (int i = 0; i < n; i++) _in.Enqueue(_buffer[i]);
            }
            while (_out.Count > 0)
            {
                int count = Math.Min(_out.Count, _buffer.Length);
                var chunk = new byte[count];
                for (int i = 0; i < count; i++) chunk[i] = _out.Dequeue();
                int sent = socket.Send(chunk, 0, count, SocketFlags.None, out var error);
                if (error is not (SocketError.Success or SocketError.WouldBlock)) { Close(); return; }
                if (sent < count)
                {
                    // Lo que no ha cabido vuelve al principio de la cola
                    var rest = chunk.AsSpan(Math.Max(0, sent)).ToArray().Concat(_out).ToArray();
                    _out.Clear();
                    foreach (byte b in rest) _out.Enqueue(b);
                    break;
                }
            }
        }
        catch (SocketException) { Close(); }
        catch (ObjectDisposedException) { Close(); }
    }

    public void Send(byte value)
    {
        if (_socket != null && _out.Count < 1 << 20) _out.Enqueue(value);
    }

    public bool TryRead(out byte value) => _in.TryDequeue(out value);

    public int Pending => _in.Count;

    void Close()
    {
        try { _socket?.Dispose(); } catch (SocketException) { }
        _socket = null;
        IsClosed = true;
    }

    public void Dispose()
    {
        Close();
        _connecting?.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); }, TaskScheduler.Default);
        _connecting = null;
    }
}

/// <summary>Escucha conexiones entrantes en un puerto TCP sin bloquear (se sondea con <see cref="TryAccept"/>).</summary>
public sealed class TcpAcceptor : IDisposable
{
    readonly TcpListener _listener;

    public TcpAcceptor(int port)
    {
        Port = port;
        _listener = new TcpListener(System.Net.IPAddress.IPv6Any, port);
        _listener.Server.DualMode = true; // IPv4 e IPv6
        _listener.Start();
    }

    public int Port { get; }

    public TcpLink? TryAccept() => _listener.Pending() ? TcpLink.Accepted(_listener.AcceptSocket()) : null;

    public void Dispose() => _listener.Stop();
}
