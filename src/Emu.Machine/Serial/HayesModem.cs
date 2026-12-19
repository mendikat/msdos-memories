using System.Text;
using Emu.Hardware.Serial;

namespace Emu.Machine.Serial;

/// <summary>
/// Módem Hayes por TCP, como el de DOSBox: los programas de comunicaciones y los juegos en red por módem marcan con
/// <c>ATDT servidor:puerto</c> (o 12 cifras, como 192168001002, que se leen como una IP) y la llamada es una conexión
/// TCP. Si se configura un puerto de escucha, las conexiones entrantes hacen sonar el «RING»: <c>ATA</c> contesta, y
/// con <c>ATS0=n</c> contesta solo tras n timbrazos. En la conexión, <c>+++</c> con un segundo de silencio antes y
/// después vuelve al modo de órdenes; <c>ATO</c> regresa a la conexión y <c>ATH</c> cuelga (o bajar DTR).
/// No hay negociación telnet: los bytes pasan tal cual.
/// </summary>
public sealed class HayesModem : ISerialPeer, IDisposable
{
    const int DefaultPort = 23;
    const double RingIntervalMs = 3000;

    readonly Queue<byte> _toPc = new();
    readonly StringBuilder _command = new();
    readonly byte[] _s = new byte[32];

    [NonSerialized] TcpLink? _link;
    [NonSerialized] TcpAcceptor? _acceptor;
    [NonSerialized] TcpLink? _incoming;

    bool _echo = true, _verbose = true, _quiet, _online, _dialing, _dtr;
    char _last;            // para detectar "AT"
    int _plusCount;
    double _lastDataMs, _plusMs, _nextRingMs, _now;
    int _rings;

    public HayesModem(int? listenPort)
    {
        ListenPort = listenPort;
        Reset();
    }

    /// <summary>Puerto TCP donde se esperan llamadas (null: solo se puede marcar).</summary>
    public int? ListenPort { get; }

    /// <summary>Motivo por el que no se pudo abrir el puerto de escucha (para la interfaz).</summary>
    public string? ListenError { get; private set; }

    /// <summary>Hay una conexión establecida (aunque esté en modo de órdenes tras «+++»).</summary>
    public bool Connected => _link is { IsConnected: true };

    void Reset()
    {
        Array.Clear(_s);
        _s[2] = (byte)'+';
        _s[3] = 13;
        _s[4] = 10;
        _s[5] = 8;
        _s[12] = 50; // tiempo de guarda del escape: 50 × 20 ms
        _echo = true;
        _verbose = true;
        _quiet = false;
    }

    public byte ModemStatus =>
        (byte)(0x30 | (Connected ? 0x80 : 0) | (_incoming != null && (_now % RingIntervalMs) < 1000 ? 0x40 : 0));

    public void SetModemControl(bool dtr, bool rts)
    {
        if (_dtr && !dtr && Connected) HangUp(report: true); // &D2: bajar DTR cuelga
        _dtr = dtr;
    }

    public void Poll(double nowMs)
    {
        _now = nowMs;
        EnsureListening();

        if (_link is { } link)
        {
            link.Poll();
            if (_dialing && link.IsConnected)
            {
                _dialing = false;
                _online = true;
                Result("CONNECT 57600", 1);
            }
            else if (link.IsClosed)
            {
                HangUp(report: true); // no se pudo conectar, o el otro extremo ha colgado
            }
            else if (_online)
            {
                while (_toPc.Count < 64 && link.TryRead(out byte b)) _toPc.Enqueue(b);
            }
        }

        // Escape: "+++" seguido de un segundo de silencio
        if (_plusCount == 3 && nowMs - _plusMs >= GuardMs)
        {
            _plusCount = 0;
            _online = false;
            Result("OK", 0);
        }

        // Llamada entrante: suena hasta que se contesta (ATA o S0) o cuelga quien llama
        if (_acceptor != null && _incoming is null && _link is null && _acceptor.TryAccept() is { } call)
        {
            _incoming = call;
            _rings = 0;
            _nextRingMs = nowMs;
        }
        if (_incoming is { } ringing)
        {
            ringing.Poll();
            if (ringing.IsClosed) { _incoming = null; ringing.Dispose(); }
            else if (nowMs >= _nextRingMs)
            {
                _rings++;
                _nextRingMs = nowMs + RingIntervalMs;
                Result("RING", 2);
                if (_s[0] > 0 && _rings >= _s[0]) Answer();
            }
        }
    }

    double GuardMs => _s[12] * 20.0;

    void EnsureListening()
    {
        if (ListenPort is not { } port || _acceptor != null || ListenError != null) return;
        try { _acceptor = new TcpAcceptor(port); }
        catch (System.Net.Sockets.SocketException ex) { ListenError = T($"no se pudo escuchar en el puerto {port}: {ex.Message}"); }
    }

    public bool TryReceive(out byte value) => _toPc.TryDequeue(out value);

    public void Transmit(byte value)
    {
        if (_online && _link != null)
        {
            // Posible escape: tres '+' tras el tiempo de guarda
            if (value == _s[2] && (_plusCount > 0 || _now - _lastDataMs >= GuardMs))
            {
                _plusCount++;
                _plusMs = _now;
                if (_plusCount <= 3) return; // se retienen hasta saber si es un escape
            }
            if (_plusCount > 0)
            {
                for (int i = 0; i < _plusCount; i++) _link.Send(_s[2]);
                _plusCount = 0;
            }
            _link.Send(value);
            _lastDataMs = _now;
            return;
        }
        CommandByte(value);
    }

    void CommandByte(byte value)
    {
        if (_echo) _toPc.Enqueue(value);
        char c = (char)value;
        if (value == _s[3])
        {
            string line = _command.ToString();
            _command.Clear();
            _last = '\0';
            int at = line.IndexOf("AT", StringComparison.OrdinalIgnoreCase);
            if (at >= 0) Execute(line[(at + 2)..]);
            return;
        }
        if (value == _s[5])
        {
            if (_command.Length > 0) _command.Length--;
            return;
        }
        if (value < 0x20) return;
        // A/ repite la última orden
        if ((_last is 'A' or 'a') && c == '/')
        {
            _command.Clear();
            Execute(_lastCommand);
            return;
        }
        _last = c;
        if (_command.Length < 128) _command.Append(c);
    }

    string _lastCommand = "";

    void Execute(string body)
    {
        _lastCommand = body;
        string s = body.Replace(" ", "");
        int i = 0;
        bool ok = true;
        while (i < s.Length && ok)
        {
            char cmd = char.ToUpperInvariant(s[i++]);
            switch (cmd)
            {
                case 'D':
                {
                    // Lo que queda es el número: T/P (tono/pulsos) y W , ; se ignoran
                    string target = new([.. s[i..].Where(ch => char.IsLetterOrDigit(ch) || ch is '.' or ':' or '-' or '[' or ']')]);
                    if (target.Length > 0 && char.ToUpperInvariant(target[0]) is 'T' or 'P') target = target[1..];
                    Dial(target);
                    return;
                }
                case 'A':
                    Answer();
                    return;
                case 'O':
                    Number(s, ref i);
                    if (Connected)
                    {
                        _online = true;
                        Result("CONNECT 57600", 1);
                    }
                    else Result("NO CARRIER", 3);
                    return;
                case 'H':
                    Number(s, ref i);
                    HangUp(report: false);
                    break;
                case 'Z':
                    Number(s, ref i);
                    HangUp(report: false);
                    Reset();
                    break;
                case 'E': _echo = Number(s, ref i) != 0; break;
                case 'V': _verbose = Number(s, ref i) != 0; break;
                case 'Q': _quiet = Number(s, ref i) != 0; break;
                case 'I':
                {
                    int n = Number(s, ref i);
                    Line(n == 0 ? Emu.Core.AppInfo.Name + " TCP modem" : "57600");
                    break;
                }
                case 'S':
                {
                    int reg = Number(s, ref i);
                    if (i < s.Length && s[i] == '=')
                    {
                        i++;
                        int value = Number(s, ref i);
                        if (reg < _s.Length) _s[reg] = (byte)value;
                    }
                    else if (i < s.Length && s[i] == '?')
                    {
                        i++;
                        Line(reg < _s.Length ? _s[reg].ToString("D3") : "000");
                    }
                    break;
                }
                case '&':
                    if (i < s.Length)
                    {
                        char ext = char.ToUpperInvariant(s[i++]);
                        int n = Number(s, ref i);
                        if (ext == 'F' && n == 0) Reset();
                    }
                    break;
                case '\\' or '%' or '+':
                    if (i < s.Length) i++;
                    Number(s, ref i);
                    break;
                case 'B' or 'C' or 'L' or 'M' or 'N' or 'P' or 'T' or 'W' or 'X' or 'Y':
                    Number(s, ref i);
                    break;
                default:
                    ok = false;
                    break;
            }
        }
        if (ok) Result("OK", 0);
        else Result("ERROR", 4);
    }

    static int Number(string s, ref int i)
    {
        int start = i, value = 0;
        while (i < s.Length && char.IsDigit(s[i]) && i - start < 3) value = value * 10 + (s[i++] - '0');
        return value;
    }

    /// <summary>
    /// Destino de ATD: «servidor», «servidor:puerto» o 12 cifras (IP de 4 grupos de 3, como 192168001002).
    /// Null si no se puede interpretar.
    /// </summary>
    public static (string Host, int Port)? ParseTarget(string target)
    {
        target = target.Trim();
        if (target.Length == 0) return null;
        if (target.Length == 12 && target.All(char.IsDigit))
            return (string.Join('.', Enumerable.Range(0, 4).Select(k => int.Parse(target.Substring(k * 3, 3)).ToString())), DefaultPort);
        int colon = target.LastIndexOf(':');
        if (colon > 0 && !target.EndsWith(']') && int.TryParse(target[(colon + 1)..], out int port) && port is > 0 and < 65536)
            return (target[..colon].Trim('[', ']'), port);
        return (target.Trim('[', ']'), DefaultPort);
    }

    void Dial(string target)
    {
        if (Connected || _dialing) { Result("ERROR", 4); return; }
        if (ParseTarget(target) is not { } t) { Result("NO CARRIER", 3); return; }
        _link = TcpLink.Connect(t.Host, t.Port);
        _dialing = true;
    }

    void Answer()
    {
        if (_incoming is not { } call) { Result("NO CARRIER", 3); return; }
        _incoming = null;
        _link?.Dispose();
        _link = call;
        _online = true;
        _lastDataMs = _now;
        Result("CONNECT 57600", 1);
    }

    void HangUp(bool report)
    {
        _link?.Dispose();
        _link = null;
        _online = false;
        _dialing = false;
        _plusCount = 0;
        if (report) Result("NO CARRIER", 3);
    }

    void Result(string verbose, int code)
    {
        if (_quiet) return;
        if (_verbose) Line(verbose);
        else Write($"{code}\r");
    }

    void Line(string text) => Write($"\r\n{text}\r\n");

    void Write(string text)
    {
        foreach (char c in text) _toPc.Enqueue((byte)c);
    }

    public void Dispose()
    {
        _link?.Dispose();
        _incoming?.Dispose();
        _acceptor?.Dispose();
        _link = _incoming = null;
        _acceptor = null;
    }
}
