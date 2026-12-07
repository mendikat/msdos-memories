using Emu.Core.Bus;

namespace Emu.Hardware.Audio;

/// <summary>
/// Sintetizador FM de la AdLib y la Sound Blaster: YM3812 (OPL2) o YMF262 (OPL3).
/// OPL2: 9 canales de 2 operadores, 4 formas de onda, envolventes ADSR, escalado por tecla, trémolo, vibrato,
/// realimentación y modo rítmico (5 instrumentos de percusión). Puertos 388h (dirección/estado) y 389h (datos).
/// OPL3: un segundo banco de registros (38Ah/38Bh) con otros 9 canales, 8 formas de onda, salida estéreo
/// (bits 4-5 de C0h-C8h) y canales de 4 operadores (registro 104h). Mientras el bit NEW (105h) está a cero se
/// comporta como un OPL2, que es lo que esperan los programas antiguos.
/// Los dos temporizadores se calculan con el reloj emulado: es lo que usan los programas para detectar la tarjeta
/// (y los bits 1-2 del estado, a uno en el OPL2 y a cero en el OPL3, para distinguir los dos chips).
/// La síntesis trabaja en decibelios de atenuación, como el chip, a 44,1 kHz.
/// </summary>
public sealed class Opl3 : IIoDevice, ISoundSource, IStereoSoundSource
{
    const double ChipRate = 49_716.0; // reloj del chip / 72 (OPL2) o / 288 (OPL3, con reloj de 14,3 MHz): lo mismo
    const double MaxAtt = 96.0;
    const float OutputScale = 0.22f;

    static readonly double[] MultTable = [0.5, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 10, 12, 12, 15, 15];
    static readonly int[] KslRom = [0, 32, 40, 45, 48, 51, 53, 55, 56, 58, 59, 60, 61, 62, 63, 64];
    static readonly int[] KslShift = [8, 1, 2, 0];
    static readonly int[] SlotToOperator = BuildSlotMap();
    static readonly int[] OperatorToSlot = BuildOperatorMap();
    static readonly float[] SinTable = BuildSinTable();
    static readonly float[] AttTable = BuildAttTable(); // 1/16 dB por entrada
    static readonly float[] LogSawTable = BuildLogSawTable();

    /// <summary>Parejas de canales que el registro 104h une en canales de 4 operadores (bit 0 → 0+3...).</summary>
    static readonly (int First, int Second)[] FourOpPairs = [(0, 3), (1, 4), (2, 5), (9, 12), (10, 13), (11, 14)];

    readonly Func<double> _nowMs;
    readonly Action? _beforeChange;
    readonly byte[] _regs = new byte[512];
    readonly Operator[] _ops = new Operator[36];
    readonly Channel[] _channels = new Channel[18];
    readonly int[] _opChannel = new int[36];
    int _address;
    float[] _scratchL = [], _scratchR = [];

    // Temporizadores
    double _timer1Start, _timer2Start;
    bool _timer1Running, _timer2Running;
    byte _status;

    // LFO y ruido
    double _tremoloPhase, _vibratoPhase;
    uint _noise = 1;

    /// <param name="opl3">true: YMF262 (OPL3); false: YM3812 (OPL2), sin segundo banco.</param>
    public Opl3(Func<double> nowMs, Action? beforeChange = null, bool opl3 = true)
    {
        _nowMs = nowMs;
        _beforeChange = beforeChange;
        IsOpl3 = opl3;
        for (int i = 0; i < _ops.Length; i++) _ops[i] = new Operator();
        for (int c = 0; c < 18; c++)
        {
            int bank = c / 9, local = c % 9;
            int first = bank * 18 + local % 3 + (local / 3) * 6;
            _channels[c] = new Channel { Index = c, Op1 = _ops[first], Op2 = _ops[first + 3] };
            _opChannel[first] = _opChannel[first + 3] = c;
        }
    }

    /// <summary>El chip es un OPL3 (si no, un OPL2).</summary>
    public bool IsOpl3 { get; }

    /// <summary>Volumen de salida por canal (lo fija el mezclador de la Sound Blaster Pro/16).</summary>
    public float GainLeft { get; set; } = 1;
    public float GainRight { get; set; } = 1;

    /// <summary>Puertos 388h-389h (OPL2) o 388h-38Bh (OPL3).</summary>
    public void RegisterPorts(IoBus io, ushort basePort = 0x388) => io.Register(basePort, IsOpl3 ? 4 : 2, this);

    /// <summary>Hay algún canal sonando (para pruebas y para saltarse el trabajo en silencio).</summary>
    public bool IsSilent => _ops.All(o => o.State == EnvState.Off);

    /// <summary>Modo OPL3 activado por el programa (bit NEW del registro 105h).</summary>
    bool New => IsOpl3 && (_regs[0x105] & 1) != 0;

    #region Puertos

    /// <summary>Lectura de un puerto; solo el desplazamiento dentro de los cuatro del chip importa.</summary>
    public byte In8(ushort port)
    {
        if ((port & 3) != 0) return 0xFF;
        UpdateTimers();
        return (byte)(_status | (IsOpl3 ? 0x00 : 0x06)); // bits 1-2: a uno en el OPL2, a cero en el OPL3
    }

    static readonly bool Trace = Environment.GetEnvironmentVariable("EMU_TRACE_AUDIO") == "1";

    public void Out8(ushort port, byte value)
    {
        switch (port & 3)
        {
            case 0:
                _address = value;
                break;
            case 2:
                // El segundo banco solo existe en el OPL3; fuera del modo OPL3 solo se puede llegar a 105h
                _address = IsOpl3 && (New || value == 0x05) ? 0x100 | value : value;
                break;
            default:
                if (Trace) Console.Error.WriteLine($"[OPL {_nowMs(),10:F2} ms] {_address:X3} = {value:X2}");
                WriteRegister(_address, value);
                break;
        }
    }

    public void WriteRegister(int reg, byte value)
    {
        reg &= 0x1FF;
        if (reg is >= 0x02 and <= 0x04)
        {
            WriteTimer(reg, value);
            return;
        }
        _beforeChange?.Invoke();
        _regs[reg] = value;
        int bank = reg >> 8, low = reg & 0xFF;

        if (reg is 0x01 or 0x105)
        {
            for (int i = 0; i < _ops.Length; i++) UpdateOperator(i); // formas de onda permitidas
            if (reg == 0x105) UpdateFourOp();
            return;
        }
        if (reg == 0x104)
        {
            UpdateFourOp();
            return;
        }

        switch (low & 0xE0)
        {
            case 0x20: case 0x40: case 0x60: case 0x80: case 0xE0:
                if (SlotToOperator[low & 0x1F] is int op and >= 0) UpdateOperator(bank * 18 + op);
                return;
        }
        if (low is >= 0xA0 and <= 0xA8 or >= 0xB0 and <= 0xB8 or >= 0xC0 and <= 0xC8)
        {
            UpdateChannel(bank * 9 + (low & 0x0F));
        }
        else if (reg == 0xBD)
        {
            UpdateRhythmKeys();
        }
    }

    bool Rhythm => (_regs[0xBD] & 0x20) != 0;

    void WriteTimer(int reg, byte value)
    {
        UpdateTimers();
        _regs[reg] = value;
        if (reg != 4) return;
        if ((value & 0x80) != 0)
        {
            _status = 0; // reinicia los indicadores de desbordamiento
            return;
        }
        bool start1 = (value & 0x01) != 0, start2 = (value & 0x02) != 0;
        if (start1 && !_timer1Running) _timer1Start = _nowMs();
        if (start2 && !_timer2Running) _timer2Start = _nowMs();
        _timer1Running = start1;
        _timer2Running = start2;
    }

    /// <summary>Temporizador 1: 80 µs por cuenta; temporizador 2: 320 µs. Al desbordarse marcan el estado.</summary>
    void UpdateTimers()
    {
        double now = _nowMs();
        if (_timer1Running && (_regs[4] & 0x40) == 0 && now - _timer1Start >= (256 - _regs[2]) * 0.08) _status |= 0xC0;
        if (_timer2Running && (_regs[4] & 0x20) == 0 && now - _timer2Start >= (256 - _regs[3]) * 0.32) _status |= 0xA0;
    }

    #endregion

    #region Canales y operadores

    enum EnvState { Off, Attack, Decay, Sustain, Release }

    sealed class Operator
    {
        public EnvState State;
        public double Env = MaxAtt;      // atenuación de la envolvente (dB)
        public double Phase;             // en ciclos
        public double PhaseInc;          // ciclos por muestra (sin vibrato)
        public double BaseAtt;           // nivel total + escalado por tecla (dB)
        public double AttackCoef;        // factor multiplicativo por muestra (1 = sin ataque)
        public double DecayStep, ReleaseStep; // dB por muestra
        public double SustainLevel;
        public bool Am, Vib, Sustained, InstantAttack;
        public int Wave;
        public float Out1, Out2;         // dos últimas salidas (realimentación)
    }

    sealed class Channel
    {
        public int Index;
        public required Operator Op1, Op2;
        public int Fnum, Block, Feedback;
        public bool Additive, KeyOn, Left = true, Right = true;
        public Channel? Second;          // canal de 4 operadores: el que aporta los operadores 3 y 4
        public Channel? First;           // este es el segundo de una pareja de 4 operadores
    }

    /// <summary>Canal cuyos registros de frecuencia usa el operador (el primero de la pareja en 4 operadores).</summary>
    Channel FrequencyChannel(Channel ch) => ch.First ?? ch;

    void UpdateChannel(int c)
    {
        var ch = _channels[c];
        int bank = c / 9, local = c % 9, b = bank << 8;
        bool keyOn = (_regs[b + 0xB0 + local] & 0x20) != 0;
        byte c0 = _regs[b + 0xC0 + local];
        ch.Fnum = _regs[b + 0xA0 + local] | (_regs[b + 0xB0 + local] & 0x03) << 8;
        ch.Block = (_regs[b + 0xB0 + local] >> 2) & 7;
        ch.Feedback = (c0 >> 1) & 7;
        ch.Additive = (c0 & 1) != 0;
        // Fuera del modo OPL3 la salida va a los dos lados; en OPL3, según los bits A (izquierda) y B (derecha)
        ch.Left = !New || (c0 & 0x10) != 0;
        ch.Right = !New || (c0 & 0x20) != 0;
        UpdateOperator(Array.IndexOf(_ops, ch.Op1));
        UpdateOperator(Array.IndexOf(_ops, ch.Op2));
        if (ch.Second is { } second)
        {
            UpdateOperator(Array.IndexOf(_ops, second.Op1));
            UpdateOperator(Array.IndexOf(_ops, second.Op2));
        }

        if (keyOn == ch.KeyOn) return;
        ch.KeyOn = keyOn;
        if (ch.First != null) return; // la tecla del segundo canal de una pareja no cuenta
        bool rhythm = Rhythm && c is >= 6 and <= 8;
        if (rhythm && c != 6) return;
        SetKey(ch, keyOn, keyOn);
        if (ch.Second is { } pair) SetKey(pair, keyOn, keyOn);
    }

    /// <summary>Registro 104h: qué parejas de canales forman canales de 4 operadores (solo en modo OPL3).</summary>
    void UpdateFourOp()
    {
        byte connections = New ? _regs[0x104] : (byte)0;
        for (int i = 0; i < FourOpPairs.Length; i++)
        {
            var (a, b) = FourOpPairs[i];
            bool on = (connections & (1 << i)) != 0;
            _channels[a].Second = on ? _channels[b] : null;
            _channels[b].First = on ? _channels[a] : null;
        }
        for (int c = 0; c < 18; c++) UpdateChannel(c);
    }

    void UpdateOperator(int index)
    {
        if (index < 0) return;
        var op = _ops[index];
        var ch = FrequencyChannel(_channels[_opChannel[index]]);
        int bank = index / 18, slot = (bank << 8) + OperatorToSlot[index % 18];
        byte r20 = _regs[0x20 + slot], r40 = _regs[0x40 + slot], r60 = _regs[0x60 + slot], r80 = _regs[0x80 + slot];

        op.Am = (r20 & 0x80) != 0;
        op.Vib = (r20 & 0x40) != 0;
        op.Sustained = (r20 & 0x20) != 0;
        bool ksr = (r20 & 0x10) != 0;
        double mult = MultTable[r20 & 0x0F];
        op.Wave = New ? _regs[0xE0 + slot] & 7 : (_regs[0x01] & 0x20) != 0 ? _regs[0xE0 + slot] & 3 : 0;

        // Frecuencia: f = fnum · 49716 / 2^(20 - block) · mult
        op.PhaseInc = ch.Fnum * Math.Pow(2, ch.Block) * mult * ChipRate / (1 << 20) / AudioMixer.SampleRate;

        // Escalado por tecla (KSL) y nivel total
        int ksl = (KslRom[ch.Fnum >> 6] << 2) - ((8 - ch.Block) << 5);
        if (ksl < 0) ksl = 0;
        op.BaseAtt = (r40 & 0x3F) * 0.75 + (ksl >> KslShift[r40 >> 6]) * 0.1875;

        // Velocidades de la envolvente (KSR añade la octava a la velocidad)
        int rks = (ch.Block * 2 + ((ch.Fnum >> 9) & 1)) >> (ksr ? 0 : 2);
        int ar = r60 >> 4, dr = r60 & 0x0F, sl = r80 >> 4, rr = r80 & 0x0F;
        op.SustainLevel = sl == 15 ? 93 : sl * 3.0;

        int attackRate = ar == 0 ? 0 : Math.Min(63, ar * 4 + rks);
        op.InstantAttack = attackRate >= 60;
        if (attackRate == 0) op.AttackCoef = 1;
        else
        {
            // 0-100 % en 2826 ms con AR=1, la mitad en cada paso; curva exponencial en dB como el chip
            double ms = 2826.24 / Math.Pow(2, (attackRate >> 2) - 1) * 4 / (4 + (attackRate & 3));
            op.AttackCoef = Math.Exp(Math.Log(0.1 / MaxAtt) / (ms * AudioMixer.SampleRate / 1000));
        }
        op.DecayStep = DecayStep(dr, rks);
        op.ReleaseStep = DecayStep(rr, rks);
    }

    /// <summary>Caída lineal en dB: 96 dB en 39280 ms con velocidad 1, la mitad en cada paso.</summary>
    static double DecayStep(int rate, int rks)
    {
        if (rate == 0) return 0;
        int r = Math.Min(63, rate * 4 + rks);
        double ms = 39280.64 / Math.Pow(2, (r >> 2) - 1) * 4 / (4 + (r & 3));
        return MaxAtt / (ms * AudioMixer.SampleRate / 1000);
    }

    static void SetKey(Channel ch, bool op1, bool op2)
    {
        Key(ch.Op1, op1);
        Key(ch.Op2, op2);
    }

    static void Key(Operator op, bool on)
    {
        if (on && op.State is EnvState.Off or EnvState.Release)
        {
            op.Phase = 0;
            op.State = EnvState.Attack;
            if (op.InstantAttack)
            {
                op.Env = 0;
                op.State = EnvState.Decay;
            }
        }
        else if (!on && op.State is not (EnvState.Off or EnvState.Release))
        {
            op.State = EnvState.Release;
        }
    }

    void UpdateRhythmKeys()
    {
        byte bd = _regs[0xBD];
        if (!Rhythm)
        {
            for (int c = 6; c < 9; c++) SetKey(_channels[c], _channels[c].KeyOn, _channels[c].KeyOn);
            return;
        }
        var ch6 = _channels[6];
        bool bass = (bd & 0x10) != 0 || ch6.KeyOn;
        SetKey(ch6, bass, bass);
        Key(_channels[7].Op1, (bd & 0x01) != 0); // charles (hi-hat)
        Key(_channels[7].Op2, (bd & 0x08) != 0); // caja (snare)
        Key(_channels[8].Op1, (bd & 0x04) != 0); // timbal (tom-tom)
        Key(_channels[8].Op2, (bd & 0x02) != 0); // platillo (cymbal)
    }

    #endregion

    #region Síntesis

    /// <summary>Salida mono (media de los dos lados): la AdLib y la Sound Blaster 2.0.</summary>
    public void Render(Span<float> buffer, double startMs)
    {
        if (IsSilent) return;
        if (_scratchL.Length < buffer.Length)
        {
            _scratchL = new float[buffer.Length];
            _scratchR = new float[buffer.Length];
        }
        var left = _scratchL.AsSpan(0, buffer.Length);
        var right = _scratchR.AsSpan(0, buffer.Length);
        left.Clear();
        right.Clear();
        RenderStereo(left, right, startMs);
        for (int i = 0; i < buffer.Length; i++) buffer[i] += (left[i] + right[i]) * 0.5f;
    }

    public void RenderStereo(Span<float> left, Span<float> right, double startMs)
    {
        if (IsSilent) return;
        bool rhythm = Rhythm;
        double tremoloDepth = (_regs[0xBD] & 0x80) != 0 ? 4.8 : 1.0;
        double vibratoDepth = (_regs[0xBD] & 0x40) != 0 ? 0.008 : 0.004; // 14 o 7 centésimas
        const double tremoloInc = 3.7 / AudioMixer.SampleRate, vibratoInc = 6.1 / AudioMixer.SampleRate;
        int channels = IsOpl3 ? 18 : 9;
        float gainL = OutputScale * GainLeft, gainR = OutputScale * GainRight;

        for (int i = 0; i < left.Length; i++)
        {
            _tremoloPhase = (_tremoloPhase + tremoloInc) % 1.0;
            _vibratoPhase = (_vibratoPhase + vibratoInc) % 1.0;
            double tremolo = tremoloDepth * (_tremoloPhase < 0.5 ? _tremoloPhase * 2 : 2 - _tremoloPhase * 2);
            double vibrato = 1 + vibratoDepth * Math.Sin(2 * Math.PI * _vibratoPhase);
            uint noiseBit = ((_noise >> 14) ^ _noise) & 1;
            _noise = (_noise >> 1) | (noiseBit << 22);

            float sumL = 0, sumR = 0;
            for (int c = 0; c < channels; c++)
            {
                var ch = _channels[c];
                if (ch.First != null) continue;                       // lo toca su primer canal
                if (rhythm && c is >= 6 and <= 8) continue;           // lo toca la percusión
                float s = ch.Second is { } second ? FourOpSample(ch, second, tremolo, vibrato) : ChannelSample(ch, tremolo, vibrato);
                if (ch.Left) sumL += s;
                if (ch.Right) sumR += s;
            }
            if (rhythm) RhythmSample(tremolo, vibrato, ref sumL, ref sumR);
            left[i] += sumL * gainL;
            right[i] += sumR * gainR;
        }
    }

    float ChannelSample(Channel ch, double tremolo, double vibrato)
    {
        var op1 = ch.Op1;
        var op2 = ch.Op2;
        if (op1.State == EnvState.Off && op2.State == EnvState.Off) return 0;

        float m = ModulatorSample(ch, tremolo, vibrato);
        // Conexión FM: la salida del modulador (±1) desplaza la fase del portador hasta ±4 ciclos
        float c = OperatorSample(op2, ch.Additive ? 0 : m * 4, tremolo, vibrato);
        return ch.Additive ? m + c : c;
    }

    /// <summary>Primer operador del canal, con su realimentación: (o1 + o2) · 4 · 2^(FB - 9) ciclos.</summary>
    float ModulatorSample(Channel ch, double tremolo, double vibrato)
    {
        var op1 = ch.Op1;
        double feedback = ch.Feedback == 0 ? 0 : (op1.Out1 + op1.Out2) * 4 * Math.Pow(2, ch.Feedback - 9);
        float m = OperatorSample(op1, feedback, tremolo, vibrato);
        op1.Out2 = op1.Out1;
        op1.Out1 = m;
        return m;
    }

    /// <summary>
    /// Canal de 4 operadores (OPL3). Los bits de conexión de los dos canales eligen el algoritmo:
    /// 00: 1→2→3→4; 01: (1→2) + (3→4); 10: 1 + (2→3→4); 11: 1 + (2→3) + 4.
    /// </summary>
    float FourOpSample(Channel a, Channel b, double tremolo, double vibrato)
    {
        Operator o2 = a.Op2, o3 = b.Op1, o4 = b.Op2;
        if (a.Op1.State == EnvState.Off && o2.State == EnvState.Off && o3.State == EnvState.Off && o4.State == EnvState.Off) return 0;
        float m1 = ModulatorSample(a, tremolo, vibrato);
        switch (a.Additive, b.Additive)
        {
            case (false, false):
            {
                float x2 = OperatorSample(o2, m1 * 4, tremolo, vibrato);
                float x3 = OperatorSample(o3, x2 * 4, tremolo, vibrato);
                return OperatorSample(o4, x3 * 4, tremolo, vibrato);
            }
            case (false, true):
            {
                float x2 = OperatorSample(o2, m1 * 4, tremolo, vibrato);
                float x3 = OperatorSample(o3, 0, tremolo, vibrato);
                return x2 + OperatorSample(o4, x3 * 4, tremolo, vibrato);
            }
            case (true, false):
            {
                float x2 = OperatorSample(o2, 0, tremolo, vibrato);
                float x3 = OperatorSample(o3, x2 * 4, tremolo, vibrato);
                return m1 + OperatorSample(o4, x3 * 4, tremolo, vibrato);
            }
            default:
            {
                float x2 = OperatorSample(o2, 0, tremolo, vibrato);
                float x3 = OperatorSample(o3, x2 * 4, tremolo, vibrato);
                return m1 + x3 + OperatorSample(o4, 0, tremolo, vibrato);
            }
        }
    }

    float OperatorSample(Operator op, double modulation, double tremolo, double vibrato)
    {
        double att = AdvanceEnvelope(op);
        op.Phase += op.PhaseInc * (op.Vib ? vibrato : 1);
        if (op.Phase >= 1) op.Phase -= Math.Floor(op.Phase);
        if (op.State == EnvState.Off) return 0;
        att += op.BaseAtt + (op.Am ? tremolo : 0);
        if (att >= MaxAtt) return 0;
        return Wave(op.Wave, op.Phase + modulation) * AttTable[(int)(att * 16)];
    }

    /// <summary>Avanza la envolvente una muestra y devuelve su atenuación en dB.</summary>
    static double AdvanceEnvelope(Operator op)
    {
        switch (op.State)
        {
            case EnvState.Attack:
                op.Env *= op.AttackCoef;
                if (op.Env < 0.1)
                {
                    op.Env = 0;
                    op.State = EnvState.Decay;
                }
                break;
            case EnvState.Decay:
                op.Env += op.DecayStep;
                if (op.Env >= op.SustainLevel)
                {
                    op.Env = op.SustainLevel;
                    op.State = EnvState.Sustain;
                }
                break;
            case EnvState.Sustain:
                // Con EGT=0 (sonido percusivo) la nota sigue cayendo a la velocidad de relajación
                if (!op.Sustained) op.Env += op.ReleaseStep;
                break;
            case EnvState.Release:
                op.Env += op.ReleaseStep;
                break;
        }
        if (op.Env >= MaxAtt && op.State is EnvState.Release or EnvState.Sustain)
        {
            op.Env = MaxAtt;
            op.State = EnvState.Off;
        }
        return op.Env;
    }

    static float Wave(int wave, double phase)
    {
        phase -= Math.Floor(phase);
        int index = (int)(phase * 1024) & 1023;
        bool firstHalf = index < 512;
        return wave switch
        {
            0 => SinTable[index],
            1 => firstHalf ? SinTable[index] : 0,                              // media onda
            2 => Math.Abs(SinTable[index]),                                    // onda rectificada
            3 => (index & 256) == 0 ? Math.Abs(SinTable[index]) : 0,           // cuartos de onda (pulsos)
            4 => firstHalf ? SinTable[(index * 2) & 1023] : 0,                 // OPL3: seno alterno (doble frecuencia)
            5 => firstHalf ? Math.Abs(SinTable[(index * 2) & 1023]) : 0,       // OPL3: camello (rectificada alterna)
            6 => firstHalf ? 1 : -1,                                           // OPL3: cuadrada
            _ => firstHalf ? LogSawTable[index] : -LogSawTable[1023 - index],  // OPL3: cuadrada derivada (exponencial)
        };
    }

    /// <summary>
    /// Modo rítmico: bombo (canal 6 completo), charles y caja (canal 7), timbal y platillo (canal 8).
    /// El charles, la caja y el platillo combinan bits de fase de dos operadores con ruido, como el chip.
    /// Cada instrumento sale por los lados que indique su canal.
    /// </summary>
    void RhythmSample(double tremolo, double vibrato, ref float left, ref float right)
    {
        var ch6 = _channels[6];
        var ch7 = _channels[7];
        var ch8 = _channels[8];
        float bass = ChannelSample(ch6, tremolo, vibrato) * 2;
        var hh = ch7.Op1;
        var sd = ch7.Op2;
        var tt = ch8.Op1;
        var cy = ch8.Op2;

        // Los cuatro avanzan su fase aunque no suenen: el charles y el platillo dependen de ellas
        int phaseHh = (int)(hh.Phase * 1024) & 1023, phaseCy = (int)(cy.Phase * 1024) & 1023;
        uint noise = _noise & 1;
        int rmXor = (((phaseHh >> 2) ^ (phaseHh >> 7)) | ((phaseCy >> 3) ^ (phaseCy >> 5)) | ((phaseHh >> 3) ^ (phaseCy >> 3))) & 1;

        float s7 = RhythmOperator(hh, ((rmXor << 9) | ((rmXor ^ noise) != 0 ? 0xD0 : 0x34)) / 1024.0, tremolo, vibrato);
        int bit8 = (phaseHh >> 8) & 1;
        s7 += RhythmOperator(sd, ((bit8 << 9) | ((bit8 ^ (int)noise) << 8)) / 1024.0, tremolo, vibrato);
        float s8 = OperatorSample(tt, 0, tremolo, vibrato);
        s8 += RhythmOperator(cy, ((rmXor << 9) | 0x80) / 1024.0, tremolo, vibrato);
        s7 *= 2;
        s8 *= 2;

        if (ch6.Left) left += bass;
        if (ch6.Right) right += bass;
        if (ch7.Left) left += s7;
        if (ch7.Right) right += s7;
        if (ch8.Left) left += s8;
        if (ch8.Right) right += s8;
    }

    /// <summary>Operador de percusión: avanza su fase normal (la usan los demás) pero suena con una fase dada.</summary>
    float RhythmOperator(Operator op, double phase, double tremolo, double vibrato)
    {
        double att = AdvanceEnvelope(op);
        op.Phase += op.PhaseInc * (op.Vib ? vibrato : 1);
        if (op.Phase >= 1) op.Phase -= Math.Floor(op.Phase);
        if (op.State == EnvState.Off) return 0;
        att += op.BaseAtt + (op.Am ? tremolo : 0);
        if (att >= MaxAtt) return 0;
        return Wave(op.Wave, phase) * AttTable[(int)(att * 16)];
    }

    #endregion

    #region Tablas

    /// <summary>Registro 20h-35h (y 40h, 60h, 80h, E0h) → operador del banco; las posiciones 6, 7, 0Eh, 0Fh y 16h+ no existen.</summary>
    static int[] BuildSlotMap()
    {
        var map = new int[32];
        Array.Fill(map, -1);
        int op = 0;
        foreach (int group in new[] { 0x00, 0x08, 0x10 })
            for (int i = 0; i < 6; i++) map[group + i] = op++;
        return map;
    }

    static int[] BuildOperatorMap()
    {
        var map = new int[18];
        for (int slot = 0; slot < 32; slot++)
            if (SlotToOperator[slot] >= 0) map[SlotToOperator[slot]] = slot;
        return map;
    }

    static float[] BuildSinTable()
    {
        var t = new float[1024];
        for (int i = 0; i < t.Length; i++) t[i] = (float)Math.Sin(2 * Math.PI * (i + 0.5) / 1024);
        return t;
    }

    static float[] BuildAttTable()
    {
        var t = new float[(int)(MaxAtt * 16) + 1];
        for (int i = 0; i < t.Length; i++) t[i] = (float)Math.Pow(10, -i / 16.0 / 20);
        return t;
    }

    /// <summary>Forma de onda 7: la atenuación crece 6 dB cada 32 pasos de fase (96 dB en media onda).</summary>
    static float[] BuildLogSawTable()
    {
        var t = new float[1024];
        for (int i = 0; i < 512; i++) t[i] = (float)Math.Pow(10, -(i * 6.0206 / 32) / 20);
        return t;
    }

    #endregion
}
