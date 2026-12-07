using Emu.Core.Bus;

namespace Emu.Hardware.Audio;

/// <summary>Destino de los mensajes MIDI que envía el programa emulado (sintetizador del anfitrión).</summary>
public interface IMidiOutput
{
    /// <summary>Mensaje corto empaquetado como en midiOutShortMsg: estado | dato1 &lt;&lt; 8 | dato2 &lt;&lt; 16.</summary>
    void Send(uint message);

    /// <summary>Mensaje de sistema exclusivo completo (de F0h a F7h, ambos incluidos).</summary>
    void SendSysEx(ReadOnlySpan<byte> message);
}

/// <summary>
/// Roland MPU-401 en 330h (datos) y 331h (estado/órdenes), en modo UART: lo que usan casi todos los juegos para
/// la música General MIDI. Responde al reinicio (FFh) y a la entrada en modo UART (3Fh) con el acuse FEh, y
/// reenvía a <see cref="Output"/> los bytes de datos ya agrupados en mensajes MIDI (con estado implícito).
/// No genera interrupciones: los juegos en modo UART consultan el puerto de estado.
/// </summary>
public sealed class Mpu401 : IIoDevice
{
    public const ushort DefaultPort = 0x330;
    const byte Ack = 0xFE;

    readonly Queue<byte> _input = new();
    byte _lastRead = Ack;
    bool _uart;

    // Mensaje en curso
    byte _status;          // estado actual (también el implícito para mensajes de canal)
    readonly byte[] _data = new byte[2];
    int _dataCount, _dataNeeded;
    readonly List<byte> _sysEx = [];
    bool _inSysEx;

    /// <summary>Sintetizador al que se envía la música (null: se descarta, pero el juego sigue detectando la tarjeta).</summary>
    public IMidiOutput? Output { get; set; }

    /// <summary>True cuando el programa ha puesto la tarjeta en modo UART.</summary>
    public bool UartMode => _uart;

    public void RegisterPorts(IoBus io, ushort basePort = DefaultPort) => io.Register(basePort, 2, this);

    public byte In8(ushort port)
    {
        if ((port & 1) == 0)
        {
            if (_input.Count > 0) _lastRead = _input.Dequeue();
            return _lastRead;
        }
        // Estado: bit 6 (DRR) a 0 = se puede escribir; bit 7 (DSR) a 0 = hay un byte para leer
        return (byte)(0x3F | (_input.Count == 0 ? 0x80 : 0));
    }

    public void Out8(ushort port, byte value)
    {
        if ((port & 1) == 0) WriteData(value);
        else Command(value);
    }

    void Command(byte command)
    {
        switch (command)
        {
            case 0xFF: // reinicio: sale del modo UART
                _input.Clear();
                _uart = false;
                ResetParser();
                _input.Enqueue(Ack);
                break;
            case 0x3F: // modo UART
                _uart = true;
                _input.Enqueue(Ack);
                break;
            case 0xAC: // versión del firmware
                _input.Enqueue(Ack);
                _input.Enqueue(0x15);
                break;
            case 0xAD: // revisión
                _input.Enqueue(Ack);
                _input.Enqueue(0x01);
                break;
            default:
                // En modo UART la tarjeta solo atiende al reinicio; en modo inteligente se acusan todas las órdenes
                if (!_uart) _input.Enqueue(Ack);
                break;
        }
    }

    void ResetParser()
    {
        _status = 0;
        _dataCount = 0;
        _dataNeeded = 0;
        _inSysEx = false;
        _sysEx.Clear();
    }

    void WriteData(byte b)
    {
        if (b >= 0xF8) return; // tiempo real (reloj, start/stop, active sensing...): no interrumpe nada

        if (_inSysEx)
        {
            if (b < 0x80)
            {
                if (_sysEx.Count < 4096) _sysEx.Add(b);
                return;
            }
            _sysEx.Add(0xF7);
            Output?.SendSysEx(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_sysEx));
            _sysEx.Clear();
            _inSysEx = false;
            if (b == 0xF7) return;
        }

        if (b >= 0x80)
        {
            if (b == 0xF0)
            {
                _inSysEx = true;
                _sysEx.Add(0xF0);
                _status = 0;
                return;
            }
            _status = b;
            _dataCount = 0;
            _dataNeeded = DataBytes(b);
            if (_dataNeeded == 0)
            {
                Output?.Send(b);
                if (b >= 0xF0) _status = 0; // los mensajes de sistema anulan el estado implícito
            }
            return;
        }

        if (_status == 0) return; // dato suelto sin estado
        _data[_dataCount++] = b;
        if (_dataCount < _dataNeeded) return;

        uint message = _status | (uint)_data[0] << 8 | (_dataNeeded > 1 ? (uint)_data[1] << 16 : 0);
        Output?.Send(message);
        _dataCount = 0;
        if (_status >= 0xF0) _status = 0;
    }

    static int DataBytes(byte status) => (status & 0xF0) switch
    {
        0xC0 or 0xD0 => 1,
        0xF0 => status switch { 0xF1 or 0xF3 => 1, 0xF2 => 2, _ => 0 },
        _ => 2,
    };
}
