using Emu.Core.Bus;

namespace Emu.Hardware.Audio;

/// <summary>
/// SN76489 en C0h-C7h: el sonido de la Tandy 1000 y la PCjr. Tres voces de onda cuadrada y una de ruido, con 16
/// volúmenes de 2 dB. Solo se escribe; ocupa los puertos del segundo controlador de DMA, que esas máquinas no tienen.
/// </summary>
public sealed class Sn76489(Action sync) : IIoDevice, ISoundSource
{
    public const ushort Port = 0xC0;
    const double TicksPerSample = 3_579_545.0 / 16 / AudioMixer.SampleRate;
    const float Amplitude = 0.15f; // por voz

    static readonly float[] Volumes = [.. Enumerable.Range(0, 16).Select(i => i == 15 ? 0 : Amplitude * MathF.Pow(10, -i * 2 / 20f))];

    readonly int[] _period = new int[3], _counter = new int[4], _attenuation = [15, 15, 15, 15];
    readonly bool[] _high = new bool[4];
    int _noise, _shift = 0x4000, _latched;
    double _ticks;

    public void RegisterPorts(IoBus io) => io.Register(Port, 8, this);

    public byte In8(ushort port) => 0xFF;

    public void Out8(ushort port, byte value)
    {
        sync();
        if ((value & 0x80) != 0) _latched = value >> 4 & 7;
        int channel = _latched >> 1;
        if ((_latched & 1) != 0) _attenuation[channel] = value & 0x0F;
        else if (channel == 3)
        {
            _noise = value & 7;
            _shift = 0x4000; // escribir el control reinicia el registro de desplazamiento
        }
        else if ((value & 0x80) != 0) _period[channel] = _period[channel] & 0x3F0 | value & 0x0F;
        else _period[channel] = _period[channel] & 0x0F | (value & 0x3F) << 4;
    }

    static int Period(int value) => value == 0 ? 0x400 : value;

    void Tick()
    {
        for (int c = 0; c < 3; c++)
        {
            if (--_counter[c] > 0) continue;
            _counter[c] = Period(_period[c]);
            _high[c] = !_high[c];
            if (c == 2 && (_noise & 3) == 3 && _high[2]) ShiftNoise(); // ruido al ritmo de la tercera voz
        }
        if ((_noise & 3) == 3 || --_counter[3] > 0) return;
        _counter[3] = 0x20 << (_noise & 3);
        ShiftNoise();
    }

    void ShiftNoise()
    {
        int feedback = (_noise & 4) != 0 ? (_shift ^ _shift >> 1) & 1 : _shift & 1; // ruido blanco o periódico
        _shift = _shift >> 1 | feedback << 14;
        _high[3] = (_shift & 1) != 0;
    }

    public void Render(Span<float> buffer, double startMs)
    {
        if (_attenuation is [15, 15, 15, 15]) return;
        for (int i = 0; i < buffer.Length; i++)
        {
            // Media de los estados del chip durante la muestra: quita casi todo el aliasing de las ondas cuadradas
            _ticks += TicksPerSample;
            int ticks = (int)_ticks;
            _ticks -= ticks;
            float sum = 0;
            for (int t = 0; t < ticks; t++)
            {
                Tick();
                for (int c = 0; c < 4; c++)
                {
                    float volume = Volumes[_attenuation[c]];
                    sum += _high[c] ? volume : -volume;
                }
            }
            buffer[i] += sum / ticks;
        }
    }
}
