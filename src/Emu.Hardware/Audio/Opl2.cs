using Emu.Core.Bus;

namespace Emu.Hardware.Audio;

/// <summary>
/// Sintetizador FM YM3812 (OPL2) de la AdLib y la Sound Blaster: 9 canales de 2 operadores, 4 formas de onda,
/// envolventes ADSR, escalado por tecla, trémolo, vibrato, realimentación y modo rítmico (5 instrumentos de
/// percusión). Puertos 388h (dirección/estado) y 389h (datos). Los dos temporizadores se calculan con el
/// reloj emulado: es lo que usan los programas para detectar la tarjeta.
/// La síntesis trabaja en decibelios de atenuación, como el chip, a 44,1 kHz.
/// </summary>
public sealed class Opl2 : IIoDevice, ISoundSource
{
    const double ChipRate = 49_716.0; // reloj del chip / 72
    const double MaxAtt = 96.0;
    const float OutputScale = 0.22f;

    static readonly double[] MultTable = [0.5, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 10, 12, 12, 15, 15];
    static readonly int[] KslRom = [0, 32, 40, 45, 48, 51, 53, 55, 56, 58, 59, 60, 61, 62, 63, 64];
    static readonly int[] KslShift = [8, 1, 2, 0];
    static readonly int[] SlotToOperator = BuildSlotMap();
    static readonly float[] SinTable = BuildSinTable();
    static readonly float[] AttTable = BuildAttTable(); // 1/16 dB por entrada

    readonly Func<double> _nowMs;
    readonly Action? _beforeChange;
    readonly byte[] _regs = new byte[256];
    readonly Operator[] _ops = new Operator[18];
    readonly Channel[] _channels = new Channel[9];
    byte _address;

    // Temporizadores
    double _timer1Start, _timer2Start;
    bool _timer1Running, _timer2Running;
    byte _status;

    // LFO y ruido
    double _tremoloPhase, _vibratoPhase;
    uint _noise = 1;

    public Opl2(Func<double> nowMs, Action? beforeChange = null)
    {
        _nowMs = nowMs;
        _beforeChange = beforeChange;
        for (int i = 0; i < 18; i++) _ops[i] = new Operator();
        for (int c = 0; c < 9; c++)
        {
            int first = c % 3 + (c / 3) * 6;
            _channels[c] = new Channel { Op1 = _ops[first], Op2 = _ops[first + 3] };
        }
    }

    public void RegisterPorts(IoBus io, ushort basePort = 0x388) => io.Register(basePort, 2, this);

    /// <summary>Hay algún canal sonando (para pruebas y para saltarse el trabajo en silencio).</summary>
    public bool IsSilent => _ops.All(o => o.State == EnvState.Off);

    #region Puertos

    public byte In8(ushort port)
    {
        if ((port & 1) != 0) return 0xFF;
        UpdateTimers();
        return (byte)(_status | 0x06); // bits 1-2 a uno: OPL2 (el OPL3 los devuelve a cero)
    }

    static readonly bool Trace = Environment.GetEnvironmentVariable("EMU_TRACE_AUDIO") == "1";

    public void Out8(ushort port, byte value)
    {
        if (Trace && (port & 1) != 0) Console.Error.WriteLine($"[OPL {_nowMs(),10:F2} ms] {_address:X2} = {value:X2}");
        if ((port & 1) == 0)
        {
            _address = value;
            return;
        }
        WriteRegister(_address, value);
    }

    public void WriteRegister(int reg, byte value)
    {
        reg &= 0xFF;
        if (reg is >= 0x02 and <= 0x04)
        {
            WriteTimer(reg, value);
            return;
        }
        _beforeChange?.Invoke();
        _regs[reg] = value;
        if (reg == 0x01)
        {
            for (int i = 0; i < 18; i++) UpdateOperator(i); // bit 5: permite las formas de onda 1-3
            return;
        }

        switch (reg & 0xE0)
        {
            case 0x20: case 0x40: case 0x60: case 0x80: case 0xE0:
                if (SlotToOperator[reg & 0x1F] is int op and >= 0) UpdateOperator(op);
                return;
        }
        if (reg is >= 0xA0 and <= 0xA8 or >= 0xB0 and <= 0xB8 or >= 0xC0 and <= 0xC8)
        {
            int c = reg & 0x0F;
            if (c > 8) return;
            var ch = _channels[c];
            bool keyOn = (_regs[0xB0 + c] & 0x20) != 0;
            ch.Fnum = _regs[0xA0 + c] | (_regs[0xB0 + c] & 0x03) << 8;
            ch.Block = (_regs[0xB0 + c] >> 2) & 7;
            ch.Feedback = (_regs[0xC0 + c] >> 1) & 7;
            ch.Additive = (_regs[0xC0 + c] & 1) != 0;
            UpdateOperator(Array.IndexOf(_ops, ch.Op1));
            UpdateOperator(Array.IndexOf(_ops, ch.Op2));
            if (keyOn != ch.KeyOn)
            {
                ch.KeyOn = keyOn;
                bool rhythm = Rhythm && c >= 6;
                if (!rhythm || c == 6) SetKey(ch, keyOn, keyOn);
            }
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

    #region Operadores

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
        public required Operator Op1, Op2;
        public int Fnum, Block, Feedback;
        public bool Additive, KeyOn;
    }

    Channel ChannelOf(int op) => _channels.First(c => c.Op1 == _ops[op] || c.Op2 == _ops[op]);

    void UpdateOperator(int index)
    {
        if (index < 0) return;
        var op = _ops[index];
        var ch = ChannelOf(index);
        int slot = Array.IndexOf(SlotToOperator, index);
        byte r20 = _regs[0x20 + slot], r40 = _regs[0x40 + slot], r60 = _regs[0x60 + slot], r80 = _regs[0x80 + slot];

        op.Am = (r20 & 0x80) != 0;
        op.Vib = (r20 & 0x40) != 0;
        op.Sustained = (r20 & 0x20) != 0;
        bool ksr = (r20 & 0x10) != 0;
        double mult = MultTable[r20 & 0x0F];
        op.Wave = (_regs[0x01] & 0x20) != 0 ? _regs[0xE0 + slot] & 3 : 0;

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

    void SetKey(Channel ch, bool op1, bool op2)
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

    public void Render(Span<float> buffer, double startMs)
    {
        if (IsSilent) return;
        bool rhythm = Rhythm;
        double tremoloDepth = (_regs[0xBD] & 0x80) != 0 ? 4.8 : 1.0;
        double vibratoDepth = (_regs[0xBD] & 0x40) != 0 ? 0.008 : 0.004; // 14 o 7 centésimas
        const double tremoloInc = 3.7 / AudioMixer.SampleRate, vibratoInc = 6.1 / AudioMixer.SampleRate;

        for (int i = 0; i < buffer.Length; i++)
        {
            _tremoloPhase = (_tremoloPhase + tremoloInc) % 1.0;
            _vibratoPhase = (_vibratoPhase + vibratoInc) % 1.0;
            double tremolo = tremoloDepth * (_tremoloPhase < 0.5 ? _tremoloPhase * 2 : 2 - _tremoloPhase * 2);
            double vibrato = 1 + vibratoDepth * Math.Sin(2 * Math.PI * _vibratoPhase);
            uint noiseBit = ((_noise >> 14) ^ _noise) & 1;
            _noise = (_noise >> 1) | (noiseBit << 22);

            float sum = 0;
            int melodic = rhythm ? 6 : 9;
            for (int c = 0; c < melodic; c++) sum += ChannelSample(_channels[c], tremolo, vibrato);
            if (rhythm) sum += RhythmSample(tremolo, vibrato) * 2;
            buffer[i] += sum * OutputScale;
        }
    }

    float ChannelSample(Channel ch, double tremolo, double vibrato)
    {
        var op1 = ch.Op1;
        var op2 = ch.Op2;
        if (op1.State == EnvState.Off && op2.State == EnvState.Off) return 0;

        // Realimentación del modulador: (o1 + o2) · 4 · 2^(FB - 9) ciclos
        double feedback = ch.Feedback == 0 ? 0 : (op1.Out1 + op1.Out2) * 4 * Math.Pow(2, ch.Feedback - 9);
        float m = OperatorSample(op1, feedback, tremolo, vibrato);
        op1.Out2 = op1.Out1;
        op1.Out1 = m;
        // Conexión FM: la salida del modulador (±1) desplaza la fase del portador hasta ±4 ciclos
        float c = OperatorSample(op2, ch.Additive ? 0 : m * 4, tremolo, vibrato);
        return ch.Additive ? m + c : c;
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
        float s = SinTable[index];
        return wave switch
        {
            1 => index < 512 ? s : 0,                    // media onda
            2 => Math.Abs(s),                            // onda rectificada
            3 => (index & 256) == 0 ? Math.Abs(s) : 0,   // cuartos de onda (pulsos)
            _ => s,
        };
    }

    /// <summary>
    /// Modo rítmico: bombo (canal 6 completo), charles y caja (canal 7), timbal y platillo (canal 8).
    /// El charles, la caja y el platillo combinan bits de fase de dos operadores con ruido, como el chip.
    /// </summary>
    float RhythmSample(double tremolo, double vibrato)
    {
        float sum = ChannelSample(_channels[6], tremolo, vibrato);
        var hh = _channels[7].Op1;
        var sd = _channels[7].Op2;
        var tt = _channels[8].Op1;
        var cy = _channels[8].Op2;

        // Los cuatro avanzan su fase aunque no suenen: el charles y el platillo dependen de ellas
        int phaseHh = (int)(hh.Phase * 1024) & 1023, phaseCy = (int)(cy.Phase * 1024) & 1023;
        uint noise = _noise & 1;
        int rmXor = (((phaseHh >> 2) ^ (phaseHh >> 7)) | ((phaseCy >> 3) ^ (phaseCy >> 5)) | ((phaseHh >> 3) ^ (phaseCy >> 3))) & 1;

        sum += RhythmOperator(hh, ((rmXor << 9) | ((rmXor ^ noise) != 0 ? 0xD0 : 0x34)) / 1024.0, tremolo, vibrato);
        int bit8 = (phaseHh >> 8) & 1;
        sum += RhythmOperator(sd, ((bit8 << 9) | ((bit8 ^ (int)noise) << 8)) / 1024.0, tremolo, vibrato);
        sum += OperatorSample(tt, 0, tremolo, vibrato);
        sum += RhythmOperator(cy, ((rmXor << 9) | 0x80) / 1024.0, tremolo, vibrato);
        return sum;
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

    /// <summary>Registro 20h-35h (y 40h, 60h, 80h, E0h) → operador; las posiciones 6, 7, 0Eh, 0Fh y 16h+ no existen.</summary>
    static int[] BuildSlotMap()
    {
        var map = new int[32];
        Array.Fill(map, -1);
        int op = 0;
        foreach (int group in new[] { 0x00, 0x08, 0x10 })
            for (int i = 0; i < 6; i++) map[group + i] = op++;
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

    #endregion
}
