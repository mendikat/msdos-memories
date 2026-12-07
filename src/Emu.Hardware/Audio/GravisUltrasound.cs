using Emu.Core;
using Emu.Core.Bus;
using Emu.Core.Timing;

namespace Emu.Hardware.Audio;

/// <summary>
/// Gravis Ultrasound (sintetizador GF1 de tabla de ondas, 1 MB de memoria propia). Los programas cargan las muestras en
/// su DRAM (por DMA o por el puerto 3X7) y la tarjeta las reproduce con hasta 32 voces, cada una con su frecuencia,
/// bucles (también de ida y vuelta), rampa de volumen logarítmica y panorama. Los finales de onda y de rampa, los
/// temporizadores y el final del DMA generan IRQ. Puertos: 2X0-2XF y 3X0-3X7 (X = 4 en 240h). La frecuencia de
/// salida depende de las voces activas: 617 400 Hz / voces (44,1 kHz con 14).
/// </summary>
public sealed class GravisUltrasound : IIoDevice, IStereoSoundSource
{
    public const ushort DefaultBase = 0x240;
    public const int DefaultIrq = 5, DefaultDma = 3;
    public const int MemorySize = 1024 * 1024;
    const double VoiceClock = 617_400;

    sealed class Voice
    {
        public byte Control = 0x03;    // bit 0 parada, 1 parar, 2 16 bits, 3 bucle, 4 ida y vuelta, 5 IRQ, 6 hacia atrás, 7 IRQ pendiente
        public byte VolumeControl = 0x03;
        public ushort Frequency;
        public double Start, End, Position; // en muestras (20 bits de dirección + fracción)
        public int Volume;                  // 12 bits (0-4095)
        public byte RampRate, RampStart, RampEnd;
        public byte Pan = 7;
        public double RampClock;
    }

    readonly Scheduler _scheduler;
    readonly Dma8237 _dma;
    readonly Action _raiseIrq, _lowerIrq, _sync;
    readonly ushort _base;
    readonly int _dmaChannel;
    readonly Voice[] _voices = new Voice[32];
    readonly byte[] _dram = new byte[MemorySize];

    int _activeVoices = 14;
    byte _voiceSelect, _register;
    byte _dataLow;
    uint _dramAddress;
    byte _reset;            // registro 4Ch: bit 0 en marcha, 1 DAC, 2 IRQ maestra
    byte _dmaControl;       // registro 41h
    ushort _dmaAddress;     // registro 42h
    bool _dmaIrqPending;
    byte _timerControl;     // registro 45h
    byte _timer1Count, _timer2Count;
    byte _adlibRegister, _adlibTimerFlags; // interfaz AdLib en 2X8/2X9 (temporizadores)
    bool _timer1Running, _timer2Running, _timer1Masked, _timer2Masked;
    byte _status;           // 2X6: bit 2/3 temporizadores, 5 onda, 6 rampa, 7 DMA
    bool _irqRaised;
    ScheduledEvent? _timer1, _timer2, _dmaEvent, _tick;

    public GravisUltrasound(Scheduler scheduler, Dma8237 dma, Action raiseIrq, Action lowerIrq, Action sync,
        ushort basePort = DefaultBase, int dmaChannel = DefaultDma)
    {
        _scheduler = scheduler;
        _dma = dma;
        _raiseIrq = raiseIrq;
        _lowerIrq = lowerIrq;
        _sync = sync;
        _base = basePort;
        _dmaChannel = dmaChannel;
        for (int i = 0; i < _voices.Length; i++) _voices[i] = new Voice();
    }

    public void RegisterPorts(IoBus io)
    {
        io.Register(_base, 16, this);
        io.Register((ushort)(_base + 0x100), 8, this);
    }

    /// <summary>La tarjeta está en marcha (fuera de reset) con el DAC activo.</summary>
    public bool Running => (_reset & 0x03) == 0x03;

    /// <summary>Memoria de la tarjeta (para pruebas).</summary>
    public ReadOnlySpan<byte> Dram => _dram;

    /// <summary>Hay una IRQ pendiente (para pruebas).</summary>
    public bool IrqPending => _irqRaised;

    #region Puertos

    public byte In8(ushort port)
    {
        int offset = port - _base;
        switch (offset)
        {
            case 0x006: return Status();
            case 0x008: return AdlibStatus();
            case 0x00A: return 0;
            case 0x100: return 0x02;           // MIDI: listo para enviar
            case 0x101: return 0;
            case 0x102: return _voiceSelect;
            case 0x103: return _register;
            case 0x104: return (byte)ReadRegister();
            case 0x105: return (byte)(ReadRegister() >> 8);
            case 0x107: return _dram[_dramAddress & (MemorySize - 1)];
            default: return 0xFF;
        }
    }

    public void Out8(ushort port, byte value)
    {
        int offset = port - _base;
        switch (offset)
        {
            case 0x008: _adlibRegister = value; break;
            case 0x009: AdlibWrite(value); break;
            case 0x102: _voiceSelect = (byte)(value & 0x1F); break;
            case 0x103: _register = value; break;
            case 0x104: _dataLow = value; break;
            case 0x105: WriteRegister(value); break;
            case 0x107: _dram[_dramAddress & (MemorySize - 1)] = value; break;
            // 2X0 (mezcla), 2XB (IRQ/DMA), 2XF, MIDI: se aceptan; la IRQ y el DMA son los configurados
        }
    }

    byte Status()
    {
        byte s = _status;
        if (_voices.Take(_activeVoices).Any(v => (v.Control & 0x80) != 0)) s |= 0x20;
        if (_voices.Take(_activeVoices).Any(v => (v.VolumeControl & 0x80) != 0)) s |= 0x40;
        if (_dmaIrqPending) s |= 0x80;
        return s;
    }

    #endregion

    #region Registros del GF1

    Voice Current => _voices[_voiceSelect];

    void WriteRegister(byte high)
    {
        _sync();
        ushort word = (ushort)(high << 8 | _dataLow);
        var v = Current;
        switch (_register)
        {
            case 0x00:
                v.Control = (byte)(high & 0x7F | v.Control & 0x80);
                if ((high & 0x20) == 0) v.Control &= 0x7F; // sin IRQ de onda: se olvida la pendiente
                break;
            case 0x01: v.Frequency = word; break;
            case 0x02: v.Start = SetHigh(v.Start, word); break;
            case 0x03: v.Start = SetLow(v.Start, word); break;
            case 0x04: v.End = SetHigh(v.End, word); break;
            case 0x05: v.End = SetLow(v.End, word); break;
            case 0x06: v.RampRate = high; break;
            case 0x07: v.RampStart = high; break;
            case 0x08: v.RampEnd = high; break;
            case 0x09: v.Volume = word >> 4; break;
            case 0x0A: v.Position = SetHigh(v.Position, word); break;
            case 0x0B: v.Position = SetLow(v.Position, word); break;
            case 0x0C: v.Pan = (byte)(high & 0x0F); break;
            case 0x0D:
                v.VolumeControl = (byte)(high & 0x7F | v.VolumeControl & 0x80);
                if ((high & 0x20) == 0) v.VolumeControl &= 0x7F;
                break;
            case 0x0E: _activeVoices = Math.Clamp((high & 0x1F) + 1, 14, 32); break;
            case 0x41:
                _dmaControl = high;
                if ((high & 0x01) != 0) StartDma();
                break;
            case 0x42: _dmaAddress = word; break;
            case 0x43: _dramAddress = (_dramAddress & 0xF0000) | word; break;
            case 0x44: _dramAddress = (_dramAddress & 0x0FFFF) | (uint)(high & 0x0F) << 16; break;
            case 0x45:
                _timerControl = high;
                if ((high & 0x04) == 0) _status &= unchecked((byte)~0x04);
                if ((high & 0x08) == 0) _status &= unchecked((byte)~0x08);
                UpdateIrq();
                break;
            case 0x46: _timer1Count = high; break;
            case 0x47: _timer2Count = high; break;
            case 0x4C: Reset(high); break;
        }
        UpdateIrq();
    }

    ushort ReadRegister()
    {
        _sync();
        var v = Current;
        switch (_register)
        {
            case 0x80: return (ushort)(v.Control << 8);
            case 0x81: return v.Frequency;
            case 0x82: return GetHigh(v.Start);
            case 0x83: return GetLow(v.Start);
            case 0x84: return GetHigh(v.End);
            case 0x85: return GetLow(v.End);
            case 0x86: return (ushort)(v.RampRate << 8);
            case 0x87: return (ushort)(v.RampStart << 8);
            case 0x88: return (ushort)(v.RampEnd << 8);
            case 0x89: return (ushort)(v.Volume << 4);
            case 0x8A: return GetHigh(v.Position);
            case 0x8B: return GetLow(v.Position);
            case 0x8C: return (ushort)(v.Pan << 8);
            case 0x8D: return (ushort)(v.VolumeControl << 8);
            case 0x8E: return (ushort)((_activeVoices - 1 | 0xC0) << 8);
            case 0x8F: return (ushort)(IrqSource() << 8);
            case 0x41:
            {
                // Bit 6: IRQ de fin de DMA pendiente; leerlo la reconoce
                byte value = (byte)(_dmaControl & ~0x40 | (_dmaIrqPending ? 0x40 : 0));
                _dmaIrqPending = false;
                UpdateIrq();
                return (ushort)(value << 8);
            }
            case 0x42: return _dmaAddress;
            case 0x45: return (ushort)(_timerControl << 8);
            case 0x49: return 0;
            case 0x4C: return (ushort)(_reset << 8);
            default: return 0;
        }
    }

    /// <summary>
    /// Registro 8Fh: la primera voz con IRQ pendiente (bits 0-4) y de qué tipo (bit 7 = 0 onda, bit 6 = 0 rampa, en
    /// lógica negativa). Leerlo la reconoce.
    /// </summary>
    byte IrqSource()
    {
        for (int i = 0; i < _activeVoices; i++)
        {
            var v = _voices[i];
            bool wave = (v.Control & 0x80) != 0, ramp = (v.VolumeControl & 0x80) != 0;
            if (!wave && !ramp) continue;
            v.Control &= 0x7F;
            v.VolumeControl &= 0x7F;
            UpdateIrq();
            return (byte)(i | 0x20 | (wave ? 0 : 0x80) | (ramp ? 0 : 0x40));
        }
        return 0xE0;
    }

    // Direcciones: palabra alta = bits 19-7, palabra baja = bits 6-0 (en 15-9) y fracción de 4 bits (en 8-5)
    static double SetHigh(double address, ushort word)
    {
        double low = address - Math.Floor(address / 128) * 128;
        return (word & 0x1FFF) * 128 + low;
    }

    static double SetLow(double address, ushort word)
    {
        double high = Math.Floor(address / 128) * 128;
        return high + (word >> 9) + ((word >> 5) & 0x0F) / 16.0;
    }

    static ushort GetHigh(double address) => (ushort)(((int)address >> 7) & 0x1FFF);

    static ushort GetLow(double address)
    {
        int whole = (int)address;
        int fraction = (int)((address - whole) * 16) & 0x0F;
        return (ushort)((whole & 0x7F) << 9 | fraction << 5);
    }

    void Reset(byte value)
    {
        bool wasRunning = (_reset & 0x01) != 0;
        _reset = value;
        if ((value & 0x01) == 0)
        {
            // Reset del GF1: voces paradas, IRQ borradas, temporizadores y DMA detenidos
            foreach (var v in _voices)
            {
                v.Control = 0x03;
                v.VolumeControl = 0x03;
                v.Volume = 0;
                v.Pan = 7;
            }
            _status = 0;
            _dmaIrqPending = false;
            _dmaControl = 0;
            _timerControl = 0;
            _timer1Running = _timer2Running = false;
            _timer1?.Cancel();
            _timer2?.Cancel();
            _dmaEvent?.Cancel();
            _tick?.Cancel();
            _tick = null;
        }
        else if (!wasRunning) StartTick();
        UpdateIrq();
    }

    /// <summary>
    /// Mientras la tarjeta está en marcha se sincroniza el mezclador cada milisegundo: así las IRQ de fin de onda y de
    /// rampa (que se detectan al generar las muestras) llegan a tiempo para los reproductores que encadenan muestras.
    /// </summary>
    void StartTick()
    {
        _tick?.Cancel();
        _tick = _scheduler.Schedule(_scheduler.MsToTicks(1), Tick);
    }

    void Tick()
    {
        if ((_reset & 0x01) == 0) return;
        _sync();
        _tick = _scheduler.Schedule(_scheduler.MsToTicks(1), Tick);
    }

    void UpdateIrq()
    {
        bool pending = (_reset & 0x04) != 0 && (Status() & 0xEC) != 0;
        if (pending && !_irqRaised) _raiseIrq();
        else if (!pending && _irqRaised) _lowerIrq();
        _irqRaised = pending;
    }

    #endregion

    #region DMA

    void StartDma()
    {
        _dmaEvent?.Cancel();
        if ((_dmaControl & 0x02) != 0)
        {
            // De la DRAM al PC (grabar lo cargado): no se emula; se completa enseguida
            _dmaEvent = _scheduler.Schedule(_scheduler.MsToTicks(0.1), FinishDma);
            return;
        }
        int units = _dma.Remaining(_dmaChannel);
        int bytes = units * (_dmaChannel >= 4 ? 2 : 1);
        double ms = Math.Max(0.05, bytes / 650.0); // ~650 KB/s, como el ISA de la época
        _dmaEvent = _scheduler.Schedule(_scheduler.MsToTicks(ms), () => { Transfer(bytes); FinishDma(); });
    }

    void Transfer(int bytes)
    {
        var data = new byte[bytes];
        int got = _dma.Read(_dmaChannel, data);
        uint address = _dmaChannel >= 4
            ? (uint)((((_dmaAddress & 0x1FFF) << 1) | (_dmaAddress & 0xC000)) << 4)
            : (uint)_dmaAddress << 4;
        bool invert = (_dmaControl & 0x80) != 0, sixteen = (_dmaControl & 0x40) != 0;
        for (int i = 0; i < got; i++)
        {
            byte b = data[i];
            if (invert && (!sixteen || (i & 1) == 1)) b ^= 0x80; // de sin signo a con signo (en 16 bits, el byte alto)
            _dram[(address + (uint)i) & (MemorySize - 1)] = b;
        }
    }

    void FinishDma()
    {
        _sync();
        _dmaControl &= 0xFE;
        if ((_dmaControl & 0x20) != 0) _dmaIrqPending = true;
        UpdateIrq();
    }

    #endregion

    #region Temporizadores (registros 45h-47h y puertos 2X8/2X9)

    byte AdlibStatus()
    {
        byte s = 0;
        if ((_adlibTimerFlags & 0x40) != 0 && !_timer1Masked) s |= 0x40;
        if ((_adlibTimerFlags & 0x20) != 0 && !_timer2Masked) s |= 0x20;
        if (s != 0) s |= 0x80;
        return s;
    }

    void AdlibWrite(byte value)
    {
        if (_adlibRegister != 0x04) return;
        if ((value & 0x80) != 0)
        {
            // Borra los indicadores y la IRQ de los temporizadores
            _adlibTimerFlags = 0;
            _status &= unchecked((byte)~0x0C);
            UpdateIrq();
            return;
        }
        _timer1Masked = (value & 0x40) != 0;
        _timer2Masked = (value & 0x20) != 0;
        bool start1 = (value & 0x01) != 0, start2 = (value & 0x02) != 0;
        if (start1 && !_timer1Running) { _timer1Running = true; ArmTimer(1); }
        if (!start1) { _timer1Running = false; _timer1?.Cancel(); }
        if (start2 && !_timer2Running) { _timer2Running = true; ArmTimer(2); }
        if (!start2) { _timer2Running = false; _timer2?.Cancel(); }
    }

    void ArmTimer(int which)
    {
        // Temporizador 1: pasos de 80 µs; temporizador 2: de 320 µs. Cuentan desde el valor cargado hasta 256.
        double ms = which == 1 ? (256 - _timer1Count) * 0.080 : (256 - _timer2Count) * 0.320;
        var ev = _scheduler.Schedule(_scheduler.MsToTicks(ms), () => TimerExpired(which));
        if (which == 1) { _timer1?.Cancel(); _timer1 = ev; }
        else { _timer2?.Cancel(); _timer2 = ev; }
    }

    void TimerExpired(int which)
    {
        bool running = which == 1 ? _timer1Running : _timer2Running;
        if (!running) return;
        bool masked = which == 1 ? _timer1Masked : _timer2Masked;
        if (!masked) _adlibTimerFlags |= (byte)(which == 1 ? 0x40 : 0x20);
        byte enableBit = (byte)(which == 1 ? 0x04 : 0x08);
        if ((_timerControl & enableBit) != 0)
        {
            _status |= enableBit;
            UpdateIrq();
        }
        ArmTimer(which);
    }

    #endregion

    #region Síntesis

    static readonly float[] VolumeTable = BuildVolumeTable();
    static readonly float[] PanLeft = new float[16], PanRight = new float[16];

    static GravisUltrasound()
    {
        for (int p = 0; p < 16; p++)
        {
            double angle = Math.Min(p, 15) / 15.0 * Math.PI / 2;
            PanLeft[p] = (float)Math.Cos(angle);
            PanRight[p] = (float)Math.Sin(angle);
        }
    }

    /// <summary>Volumen logarítmico de 12 bits: 4 de exponente y 8 de mantisa (cada paso de exponente, ×2).</summary>
    static float[] BuildVolumeTable()
    {
        var t = new float[4096];
        for (int v = 0; v < 4096; v++) t[v] = (float)((1 << (v >> 8)) * (1 + (v & 0xFF) / 256.0) / 65536.0);
        t[0] = 0;
        return t;
    }

    public void RenderStereo(Span<float> left, Span<float> right, double startMs)
    {
        if (!Running) return;
        double framesPerSample = VoiceClock / _activeVoices / AudioMixer.SampleRate;
        bool irqBefore = _irqRaised;
        for (int i = 0; i < _activeVoices; i++)
        {
            var v = _voices[i];
            bool waveStopped = (v.Control & 0x03) != 0;
            bool rampStopped = (v.VolumeControl & 0x03) != 0;
            if (waveStopped && rampStopped && v.Volume == 0) continue;
            float panL = PanLeft[v.Pan] * 0.5f, panR = PanRight[v.Pan] * 0.5f;
            double step = (v.Frequency >> 1) / 512.0 * framesPerSample;
            for (int s = 0; s < left.Length; s++)
            {
                if ((v.Control & 0x03) == 0)
                {
                    float sample = Sample(v) * VolumeTable[v.Volume];
                    left[s] += sample * panL;
                    right[s] += sample * panR;
                    Advance(v, step);
                }
                if ((v.VolumeControl & 0x03) == 0) Ramp(v, framesPerSample);
            }
        }
        if (!irqBefore) UpdateIrq();
    }

    float Sample(Voice v)
    {
        int whole = (int)v.Position;
        float fraction = (float)(v.Position - whole);
        float a = Fetch(v, whole), b = Fetch(v, whole + 1);
        return a + (b - a) * fraction;
    }

    float Fetch(Voice v, int address)
    {
        if ((v.Control & 0x04) == 0) return (sbyte)_dram[address & (MemorySize - 1)] / 128f;
        // 16 bits: la dirección cuenta muestras dentro de un banco de 256 KB
        int physical = (address & 0xC0000) | ((address & 0x1FFFF) << 1);
        return (short)(_dram[physical & (MemorySize - 1)] | _dram[(physical + 1) & (MemorySize - 1)] << 8) / 32768f;
    }

    void Advance(Voice v, double step)
    {
        bool backwards = (v.Control & 0x40) != 0;
        v.Position += backwards ? -step : step;
        bool past = backwards ? v.Position <= v.Start : v.Position >= v.End;
        if (!past) return;

        if ((v.Control & 0x20) != 0) v.Control |= 0x80; // IRQ de fin de onda
        if ((v.Control & 0x08) != 0) // bucle
        {
            if ((v.Control & 0x10) != 0) // ida y vuelta
            {
                v.Control ^= 0x40;
                v.Position = backwards ? 2 * v.Start - v.Position : 2 * v.End - v.Position;
            }
            else v.Position = backwards ? v.End - (v.Start - v.Position) : v.Start + (v.Position - v.End);
        }
        else if ((v.VolumeControl & 0x04) == 0) // sin "rollover": la voz se para
        {
            v.Control |= 0x01;
            v.Position = backwards ? v.Start : v.End;
        }
    }

    void Ramp(Voice v, double framesPerSample)
    {
        int period = (v.RampRate >> 6) switch { 0 => 1, 1 => 8, 2 => 64, _ => 512 };
        int increment = v.RampRate & 0x3F;
        v.RampClock += framesPerSample;
        while (v.RampClock >= period)
        {
            v.RampClock -= period;
            int low = v.RampStart << 4, high = v.RampEnd << 4;
            bool down = (v.VolumeControl & 0x40) != 0;
            v.Volume += down ? -increment : increment;
            bool past = down ? v.Volume <= low : v.Volume >= high;
            if (past)
            {
                if ((v.VolumeControl & 0x20) != 0) v.VolumeControl |= 0x80;
                if ((v.VolumeControl & 0x08) != 0)
                {
                    if ((v.VolumeControl & 0x10) != 0) v.VolumeControl ^= 0x40;
                    else v.Volume = down ? high : low;
                }
                else
                {
                    v.Volume = down ? low : high;
                    v.VolumeControl |= 0x01;
                }
            }
            v.Volume = Math.Clamp(v.Volume, 0, 4095);
            if ((v.VolumeControl & 0x03) != 0) break;
        }
    }

    #endregion
}
