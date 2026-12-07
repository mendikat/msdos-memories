using Emu.Core.Bus;
using Emu.Core.Timing;
using Emu.Hardware.Audio;

namespace Emu.Hardware;

/// <summary>
/// Temporizador 8254 (puertos 40h-43h) y puerto B del sistema (61h).
/// El contador se calcula a partir del reloj emulado, sin simular cada pulso de 1,19 MHz.
/// El canal 0 genera la IRQ0; el canal 2 alimenta el altavoz.
/// </summary>
public sealed class Pit8254 : IIoDevice, ISoundSource
{
    public const double ClockHz = 1_193_181.8;
    const double ClocksPerMs = ClockHz / 1000.0;

    sealed class Channel
    {
        public int Mode = 3;
        public int Access = 3;       // 1 = byte bajo, 2 = byte alto, 3 = bajo y luego alto
        public int Reload = 0x10000; // 0 programa 65536
        public double Start;         // instante de carga, en pulsos de reloj del PIT
        public bool WriteHigh;       // siguiente escritura es el byte alto (acceso 3)
        public byte PendingLow;
        public bool ReadHigh;
        public bool Latched;
        public ushort LatchValue;
        public bool StatusLatched;
        public byte StatusValue;
        public bool Gate = true;
        public ScheduledEvent? Timer;
        public double NextFire;
    }

    readonly Scheduler _scheduler;
    readonly Action _irq0;
    readonly Channel[] _channels = [new(), new(), new()];
    byte _portB;

    public Pit8254(Scheduler scheduler, Action irq0)
    {
        _scheduler = scheduler;
        _irq0 = irq0;
        _channels[2].Gate = false;
    }

    public void RegisterPorts(IoBus io)
    {
        io.Register(0x40, 4, this);
        io.Register(0x61, 1, this);
    }

    double PitNow => _scheduler.NowMs * ClocksPerMs;

    /// <summary>Altavoz activo (puerta del canal 2 y bit de datos del puerto 61h).</summary>
    public bool SpeakerEnabled => (_portB & 0x03) == 0x03;

    /// <summary>Se invoca antes de cambiar algo que afecta al altavoz (el mezclador genera hasta ese instante).</summary>
    public Action? BeforeSpeakerChange { get; set; }

    /// <summary>Aumenta con cada escritura que afecta al altavoz (canal 2 o puerto 61h).</summary>
    public int SpeakerVersion { get; private set; }

    void SpeakerChanging()
    {
        SpeakerVersion++;
        BeforeSpeakerChange?.Invoke();
        // La muestra en curso queda a medias: lo que llevaba con el estado anterior se guarda y se suma después
        double now = PitNow, step = ClockHz / AudioMixer.SampleRate;
        double from = Math.Max(Math.Max(_carryFrom, _renderedUntil), now - step);
        if (now > from) _carry += SpeakerArea(from, now);
        _carryFrom = now;
    }

    const float SpeakerAmplitude = 0.35f;
    float _hpIn, _hpOut, _lp;
    double _carry, _carryFrom, _renderedUntil; // en pulsos del PIT

    /// <summary>Tiempo (en pulsos del PIT) que el altavoz está en alto dentro de [a, b] con el estado actual.</summary>
    double SpeakerArea(double a, double b)
    {
        if ((_portB & 0x02) == 0) return 0;
        var ch = _channels[2];
        if (!ch.Gate) return b - a;
        return HighTime(ch, b - ch.Start) - HighTime(ch, a - ch.Start);
    }

    /// <summary>Tiempo acumulado en alto desde la carga del contador (fórmula cerrada para cada modo).</summary>
    static double HighTime(Channel ch, double e)
    {
        if (e <= 0) return e; // antes de la carga la salida está en alto
        double r = ch.Reload;
        switch (ch.Mode)
        {
            case 3:
            {
                double cycles = Math.Floor(e / r);
                return cycles * (r / 2) + Math.Min(e - cycles * r, r / 2);
            }
            case 2:
            {
                double cycles = Math.Floor(e / r);
                return cycles * (r - 1) + Math.Min(e - cycles * r, r - 1);
            }
            default:
                return Math.Max(0, e - r); // modos 0/1/4/5: en bajo hasta que el contador llega a cero
        }
    }

    /// <summary>
    /// Altavoz: salida del canal 2 AND bit 1 del puerto 61h. Cada muestra es la fracción exacta de tiempo que la
    /// salida pasa en alto (así se oyen limpias tanto las notas como las voces digitalizadas por PWM, que conmutan
    /// el bit 1 o recargan el canal en modo 0). Los cambios a mitad de muestra se reparten con precisión.
    /// Un paso bajo suave hace de cono del altavoz y un paso alto quita la continua como su condensador.
    /// </summary>
    public void Render(Span<float> buffer, double startMs)
    {
        double step = ClockHz / AudioMixer.SampleRate;
        double t = startMs * ClocksPerMs;
        double end = t + step * buffer.Length;
        bool idle = (_portB & 0x02) == 0 && _carry == 0 && Math.Abs(_hpOut) < 1e-5f && _hpIn == 0 && Math.Abs(_lp) < 1e-5f;
        if (idle)
        {
            _renderedUntil = end;
            return;
        }
        for (int i = 0; i < buffer.Length; i++, t += step)
        {
            double b = t + step, area;
            if (_carryFrom > t && _carryFrom < b)
            {
                area = _carry + SpeakerArea(_carryFrom, b);
            }
            else area = SpeakerArea(t, b);
            _carry = 0;
            float level = (float)Math.Clamp(area / step, 0, 1);
            _lp += (level - _lp) * LowPass;
            float x = _lp * SpeakerAmplitude;
            _hpOut = x - _hpIn + 0.995f * _hpOut;
            _hpIn = x;
            buffer[i] += _hpOut;
        }
        _renderedUntil = end;
    }

    /// <summary>Coeficiente del paso bajo de un polo (~9 kHz a 44,1 kHz).</summary>
    static readonly float LowPass = (float)(1 - Math.Exp(-2 * Math.PI * 9000 / AudioMixer.SampleRate));

    /// <summary>Frecuencia programada en el canal 2, en Hz.</summary>
    public double SpeakerFrequency => ClockHz / _channels[2].Reload;

    /// <summary>Programa el canal 0 como lo hace el BIOS: modo 3, divisor 65536 (18,2 Hz).</summary>
    public void InitializeLikeBios()
    {
        Out8(0x43, 0x36);
        Out8(0x40, 0);
        Out8(0x40, 0);
    }

    public byte In8(ushort port)
    {
        if (port == 0x61)
        {
            byte refresh = (byte)(((long)(_scheduler.NowMs * 1000 / 15) & 1) << 4); // conmuta cada 15 µs
            byte out2 = (byte)(Output(2) ? 0x20 : 0);
            return (byte)((_portB & 0x0F) | refresh | out2);
        }
        if (port == 0x43) return 0xFF;

        var ch = _channels[port - 0x40];
        if (ch.StatusLatched)
        {
            ch.StatusLatched = false;
            return ch.StatusValue;
        }

        ushort value = ch.Latched ? ch.LatchValue : CurrentCount(ch);
        byte result;
        switch (ch.Access)
        {
            case 1: result = (byte)value; ch.Latched = false; break;
            case 2: result = (byte)(value >> 8); ch.Latched = false; break;
            default:
                result = ch.ReadHigh ? (byte)(value >> 8) : (byte)value;
                if (ch.ReadHigh) ch.Latched = false;
                ch.ReadHigh = !ch.ReadHigh;
                break;
        }
        return result;
    }

    static readonly bool TracePit = Environment.GetEnvironmentVariable("EMU_TRACE_PIT") == "1";
    static readonly bool TraceSpeaker = Environment.GetEnvironmentVariable("EMU_TRACE_SPEAKER") == "1";

    public void Out8(ushort port, byte value)
    {
        if (TraceSpeaker && port != 0x40) Console.Error.WriteLine($"[PIT {_scheduler.NowMs,10:F2} ms] OUT {port:X2},{value:X2}");
        switch (port)
        {
            case 0x61:
            {
                SpeakerChanging();
                var ch2 = _channels[2];
                bool gate = (value & 1) != 0;
                if (gate && !ch2.Gate) ch2.Start = PitNow; // flanco de subida de la puerta: el contador vuelve a empezar
                ch2.Gate = gate;
                _portB = value;
                return;
            }
            case 0x43:
                if ((value >> 6) is 2 or 3) SpeakerChanging();
                Control(value);
                return;
        }

        if (port == 0x42) SpeakerChanging();
        var ch = _channels[port - 0x40];
        switch (ch.Access)
        {
            case 1: Load(port - 0x40, value); break;
            case 2: Load(port - 0x40, value << 8); break;
            default:
                if (!ch.WriteHigh) ch.PendingLow = value;
                else Load(port - 0x40, ch.PendingLow | (value << 8));
                ch.WriteHigh = !ch.WriteHigh;
                break;
        }
    }

    void Control(byte value)
    {
        int sel = value >> 6;
        if (sel == 3)
        {
            // Read-back (8254)
            for (int i = 0; i < 3; i++)
            {
                if ((value & (2 << i)) == 0) continue;
                var c = _channels[i];
                if ((value & 0x20) == 0 && !c.Latched)
                {
                    c.Latched = true;
                    c.LatchValue = CurrentCount(c);
                    c.ReadHigh = false;
                }
                if ((value & 0x10) == 0)
                {
                    c.StatusLatched = true;
                    c.StatusValue = (byte)((Output(i) ? 0x80 : 0) | (c.Access << 4) | (c.Mode << 1));
                }
            }
            return;
        }

        var ch = _channels[sel];
        int access = (value >> 4) & 3;
        if (access == 0)
        {
            // Latch del contador
            if (!ch.Latched)
            {
                ch.Latched = true;
                ch.LatchValue = CurrentCount(ch);
                ch.ReadHigh = false;
            }
            return;
        }

        ch.Access = access;
        ch.Mode = (value >> 1) & 7;
        if (ch.Mode > 5) ch.Mode -= 4; // 6 y 7 son alias de 2 y 3
        ch.WriteHigh = false;
        ch.ReadHigh = false;
        ch.Latched = false;
    }

    void Load(int index, int count)
    {
        var ch = _channels[index];
        ch.Reload = count == 0 ? 0x10000 : count;
        if (TracePit && index == 0) Console.Error.WriteLine($"[PIT] canal 0 = {ch.Reload} ({ClockHz / ch.Reload:F1} Hz)");
        ch.Start = PitNow;
        if (index == 0) RescheduleIrq0();
    }

    void RescheduleIrq0()
    {
        var ch = _channels[0];
        ch.Timer?.Cancel();
        ch.NextFire = ch.Start + ch.Reload;
        ch.Timer = _scheduler.ScheduleAtMs(ch.NextFire / ClocksPerMs, FireIrq0);
    }

    void FireIrq0()
    {
        var ch = _channels[0];
        _irq0();
        if (ch.Mode is 2 or 3)
        {
            ch.NextFire += ch.Reload;
            ch.Timer = _scheduler.ScheduleAtMs(ch.NextFire / ClocksPerMs, FireIrq0);
        }
        else
        {
            ch.Timer = null; // modos 0/1/4/5: una sola vez
        }
    }

    ushort CurrentCount(Channel ch)
    {
        double elapsed = PitNow - ch.Start;
        int n = ch.Reload;
        long e = (long)elapsed;
        return ch.Mode switch
        {
            2 => (ushort)(n - e % n),
            3 => (ushort)((n - (2 * e) % n) & 0xFFFE),
            _ => (ushort)(n - e),
        };
    }

    bool Output(int index) => OutputAt(index, PitNow);

    /// <summary>Salida del canal en un instante dado (en pulsos de reloj del PIT).</summary>
    bool OutputAt(int index, double pitTime)
    {
        var ch = _channels[index];
        if (index == 2 && !ch.Gate) return true;
        double elapsed = pitTime - ch.Start;
        if (elapsed < 0) return true;
        return ch.Mode switch
        {
            3 => elapsed % ch.Reload < ch.Reload / 2.0,
            2 => elapsed % ch.Reload < ch.Reload - 1,
            _ => elapsed >= ch.Reload,
        };
    }
}
