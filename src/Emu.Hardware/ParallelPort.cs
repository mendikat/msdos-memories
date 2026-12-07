using Emu.Core.Bus;
using Emu.Hardware.Audio;

namespace Emu.Hardware;

/// <summary>Qué hay conectado al puerto paralelo.</summary>
public enum ParallelDevice
{
    /// <summary>Impresora (lo impreso va a un fichero).</summary>
    Printer,
    /// <summary>Covox Speech Thing: un DAC de 8 bits en las líneas de datos.</summary>
    Covox,
    /// <summary>Disney Sound Source: DAC con una FIFO de 16 bytes que se reproduce a 7 kHz.</summary>
    DisneySoundSource,
}

/// <summary>Destino de lo que se imprime (la cola de impresión del emulador).</summary>
public interface IPrinterOutput
{
    void Write(byte value);
}

/// <summary>
/// Puerto paralelo (LPT1 en 378h): datos, estado y control. Según <see cref="Device"/> lleva una impresora (cada pulso
/// de STROBE entrega el byte de datos), un Covox (cada escritura en el puerto de datos es una muestra) o un Disney
/// Sound Source (las muestras entran en la FIFO con un flanco de bajada de SELECT IN, el bit 3 del control, y suenan a
/// 7 kHz; el bit 6 del estado indica FIFO llena). No genera interrupciones: la impresora siempre está lista.
/// </summary>
public sealed class ParallelPort : IIoDevice, ISoundSource
{
    public const ushort Lpt1 = 0x378;
    const int DisneyRate = 7000, FifoSize = 16;

    readonly Action _sync;
    readonly Queue<byte> _fifo = new();
    byte _data, _control = 0x0C;
    float _level;           // Covox: nivel actual del DAC
    double _disneyPhase;    // fracción de la siguiente muestra del Sound Source
    float _disneyLevel;

    public ParallelPort(ushort basePort, ParallelDevice device, Action sync)
    {
        BasePort = basePort;
        Device = device;
        _sync = sync;
    }

    public ushort BasePort { get; }
    public ParallelDevice Device { get; }

    /// <summary>Destino de la impresora (null: lo impreso se pierde).</summary>
    public IPrinterOutput? Printer { get; set; }

    public bool IsSound => Device != ParallelDevice.Printer;

    public void RegisterPorts(IoBus io) => io.Register(BasePort, 3, this);

    public byte In8(ushort port)
    {
        switch (port - BasePort)
        {
            case 0: return _data;
            case 1:
            {
                // Bits: 7 /BUSY (1 = libre), 6 /ACK, 5 sin papel, 4 SELECT, 3 /ERROR, 2-0 a 1
                byte status = 0xDF;
                if (Device == ParallelDevice.DisneySoundSource)
                {
                    _sync(); // la FIFO se vacía al ritmo del mezclador
                    status = (byte)(_fifo.Count >= FifoSize ? status | 0x40 : status & ~0x40);
                }
                return status;
            }
            default: return (byte)(_control | 0xE0);
        }
    }

    public void Out8(ushort port, byte value)
    {
        switch (port - BasePort)
        {
            case 0:
                if (Device == ParallelDevice.Covox)
                {
                    _sync();
                    _level = (value - 128) / 128f;
                }
                _data = value;
                break;
            case 2:
            {
                byte old = _control;
                _control = (byte)(value & 0x3F);
                // STROBE (bit 0, invertido) activo: la impresora toma el byte
                if (Device == ParallelDevice.Printer && (value & 0x01) != 0 && (old & 0x01) == 0) Printer?.Write(_data);
                // Sound Source: flanco de bajada de SELECT IN (bit 3) mete el byte en la FIFO
                if (Device == ParallelDevice.DisneySoundSource && (old & 0x08) != 0 && (value & 0x08) == 0)
                {
                    _sync();
                    if (_fifo.Count < FifoSize) _fifo.Enqueue(_data);
                }
                break;
            }
        }
    }

    /// <summary>Para el BIOS (INT 17h): imprime un byte con su pulso de STROBE.</summary>
    public void BiosPrint(byte value)
    {
        Out8(BasePort, value);
        Out8((ushort)(BasePort + 2), (byte)(_control | 0x01));
        Out8((ushort)(BasePort + 2), (byte)(_control & ~0x01));
    }

    /// <summary>Estado para INT 17h (AH): como el puerto de estado, con los bits /ACK y /ERROR invertidos.</summary>
    public byte BiosStatus => (byte)((In8((ushort)(BasePort + 1)) & 0xF8) ^ 0x48);

    public void Render(Span<float> buffer, double startMs)
    {
        switch (Device)
        {
            case ParallelDevice.Covox:
                for (int i = 0; i < buffer.Length; i++) buffer[i] += _level * 0.5f;
                break;
            case ParallelDevice.DisneySoundSource:
            {
                const double step = (double)DisneyRate / AudioMixer.SampleRate;
                for (int i = 0; i < buffer.Length; i++)
                {
                    _disneyPhase += step;
                    if (_disneyPhase >= 1)
                    {
                        _disneyPhase -= 1;
                        if (_fifo.Count > 0) _disneyLevel = (_fifo.Dequeue() - 128) / 128f;
                    }
                    buffer[i] += _disneyLevel * 0.5f;
                }
                break;
            }
        }
    }
}
