using Emu.Hardware.Serial;

namespace Emu.Machine.Input;

/// <summary>
/// Ratón serie de Microsoft (dos botones, 1200 bit/s, 7 bits): el que esperan MOUSE.COM, Windows 3.0 y los
/// programas antiguos. Al activar RTS (con DTR) se identifica con una «M»; después manda un paquete de 3 bytes por
/// cada movimiento o cambio de botones. Lee el ratón del anfitrión con su propia cuenta (<see cref="HostMouse.TakeSerial"/>),
/// así puede convivir con el controlador INT 33h del BIOS.
/// </summary>
public sealed class SerialMouse : ISerialPeer
{
    /// <summary>Cuentas del ratón por pantalla completa del anfitrión (una por píxel de 640 × 480).</summary>
    const double CountsX = 640, CountsY = 480;

    readonly HostMouse _host;
    readonly Queue<byte> _out = new();
    double _restX, _restY;
    int _buttons;
    bool _powered, _rts;

    public SerialMouse(HostMouse host)
    {
        _host = host;
        host.SerialEnabled = true;
    }

    public byte ModemStatus => _powered ? (byte)0x30 : (byte)0; // CTS y DSR mientras tiene alimentación

    public void Transmit(byte value) { } // el ratón no escucha

    public void SetModemControl(bool dtr, bool rts)
    {
        bool wasReady = _powered && _rts;
        _powered = dtr;
        _rts = rts;
        // Flanco de RTS con alimentación: reinicio e identificación
        if (!wasReady && dtr && rts)
        {
            _out.Clear();
            _host.TakeSerial(); // lo movido mientras estaba apagado no cuenta
            _restX = _restY = 0;
            _out.Enqueue((byte)'M');
        }
    }

    public bool TryReceive(out byte value)
    {
        if (_out.Count == 0 && _powered && _rts) BuildPacket();
        if (_out.Count > 0)
        {
            value = _out.Dequeue();
            return true;
        }
        value = 0;
        return false;
    }

    void BuildPacket()
    {
        var (dx, dy, change) = _host.TakeSerial();
        _restX += dx * CountsX;
        _restY += dy * CountsY;
        int mx = Math.Clamp((int)Math.Truncate(_restX), -127, 127);
        int my = Math.Clamp((int)Math.Truncate(_restY), -127, 127);
        if (change >= 0) _buttons = change;
        if (mx == 0 && my == 0 && change < 0) return;
        _restX -= mx;
        _restY -= my;
        int left = (_buttons & HostMouse.Left) != 0 ? 1 : 0, right = (_buttons & HostMouse.Right) != 0 ? 1 : 0;
        _out.Enqueue((byte)(0x40 | left << 5 | right << 4 | ((my >> 6) & 3) << 2 | ((mx >> 6) & 3)));
        _out.Enqueue((byte)(mx & 0x3F));
        _out.Enqueue((byte)(my & 0x3F));
    }
}
