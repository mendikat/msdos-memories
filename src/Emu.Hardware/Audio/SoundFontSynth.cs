namespace Emu.Hardware.Audio;

/// <summary>
/// Sintetizador General MIDI por tabla de ondas con una <see cref="SoundFont"/>: 16 canales, 128 voces, envolventes,
/// dos LFO, filtro paso bajo con resonancia, reverberación y coro. Suena en el mezclador de la máquina, así que sale
/// en las grabaciones y sigue el tiempo emulado. Atiende a los controles habituales (volumen, expresión, panorama,
/// modulación, pedal, banco, afinación por RPN) y a los reinicios GM, GS y XG.
/// Se usa desde el hilo de emulación; quien envía los mensajes pone antes al día el mezclador.
/// </summary>
public sealed class SoundFontSynth : IMidiOutput, IStereoSoundSource
{
    const int MaxVoices = 128, ControlFrames = 32;
    const float MasterGain = 0.3f;

    sealed class Channel
    {
        public int Program, Bank;
        public bool Drums, Sustain;
        public int Volume, Expression, Pan, Modulation, Pressure, Reverb, Chorus, Bend;
        public double BendRange, CoarseTuning, FineTuning;
        public int RpnHigh, RpnLow, RpnData;
        public SfPreset? Preset;

        public void ResetControllers()
        {
            Expression = 127;
            Modulation = Pressure = Bend = 0;
            Sustain = false;
            RpnHigh = RpnLow = 127;
        }

        public void Reset(bool drums)
        {
            ResetControllers();
            Program = Bank = 0;
            Drums = drums;
            Volume = 100;
            Pan = 64;
            Reverb = 40;
            Chorus = 0;
            BendRange = 2;
            CoarseTuning = FineTuning = 0;
        }
    }

    readonly SoundFont _font;
    readonly Channel[] _channels = new Channel[16];
    readonly List<SoundFontVoice> _voices = [];
    readonly Stack<SoundFontVoice> _free = [];
    readonly float[] _dryL = new float[ControlFrames], _dryR = new float[ControlFrames], _reverbIn = new float[ControlFrames], _chorusIn = new float[ControlFrames];
    readonly Reverb _reverb = new();
    readonly Chorus _chorus = new();
    float _masterVolume = 1;
    bool _drumBanks; // tras un reinicio XG o GM2, los bancos 127 y 120 son baterías en cualquier canal
    long _age;
    int _tail;       // bloques que quedan de reverberación después de la última voz

    public SoundFontSynth(SoundFont font)
    {
        _font = font;
        for (int i = 0; i < 16; i++) _channels[i] = new Channel();
        Reset();
    }

    public int ActiveVoices => _voices.Count;

    /// <summary>Como al encender: sin notas y con los 16 canales en el piano (el 10, batería).</summary>
    public void Reset()
    {
        foreach (var voice in _voices) _free.Push(voice);
        _voices.Clear();
        _masterVolume = 1;
        _drumBanks = false;
        for (int i = 0; i < 16; i++)
        {
            _channels[i].Reset(drums: i == 9);
            SelectPreset(_channels[i]);
        }
    }

    void SelectPreset(Channel c) => c.Preset = _font.Find(c.Bank, c.Program, c.Drums);

    #region Mensajes

    public void Send(uint message)
    {
        int channel = (int)(message & 0x0F), d1 = (int)(message >> 8 & 0x7F), d2 = (int)(message >> 16 & 0x7F);
        var c = _channels[channel];
        switch (message & 0xF0)
        {
            case 0x80: NoteOff(channel, d1); break;
            case 0x90 when d2 == 0: NoteOff(channel, d1); break;
            case 0x90: NoteOn(channel, d1, d2); break;
            case 0xB0: Control(channel, d1, d2); break;
            case 0xC0:
                c.Program = d1;
                SelectPreset(c);
                break;
            case 0xD0: c.Pressure = d1; break;
            case 0xE0: c.Bend = (d1 | d2 << 7) - 8192; break;
        }
    }

    void Control(int channel, int control, int value)
    {
        var c = _channels[channel];
        switch (control)
        {
            case 0: // banco (vale desde el siguiente cambio de programa)
                if (_drumBanks && channel != 9) c.Drums = value is 127 or 120;
                c.Bank = c.Drums ? 0 : value;
                break;
            case 1: c.Modulation = value; break;
            case 6:
                c.RpnData = value;
                ApplyRpn(c, 0);
                break;
            case 38: ApplyRpn(c, value); break;
            case 7: c.Volume = value; break;
            case 10: c.Pan = value; break;
            case 11: c.Expression = value; break;
            case 64:
                c.Sustain = value >= 64;
                if (!c.Sustain) ReleaseHeld(channel);
                break;
            case 91: c.Reverb = value; break;
            case 93: c.Chorus = value; break;
            case 98 or 99: c.RpnHigh = c.RpnLow = 127; break; // NRPN: los datos que siguen no son para nosotros
            case 100: c.RpnLow = value; break;
            case 101: c.RpnHigh = value; break;
            case 120:
                for (int i = _voices.Count - 1; i >= 0; i--)
                    if (_voices[i].Channel == channel) RemoveVoice(i);
                break;
            case 121:
                c.ResetControllers();
                ReleaseHeld(channel);
                break;
            case >= 123:
                foreach (var v in _voices)
                    if (v.Channel == channel && !v.Releasing) ReleaseOrHold(v, c);
                break;
        }
    }

    static void ApplyRpn(Channel c, int low)
    {
        if (c.RpnHigh != 0) return;
        switch (c.RpnLow)
        {
            case 0: c.BendRange = c.RpnData + low / 100.0; break;
            case 1: c.FineTuning = ((c.RpnData << 7 | low) - 8192) / 8192.0; break;
            case 2: c.CoarseTuning = c.RpnData - 64; break;
        }
    }

    public void SendSysEx(ReadOnlySpan<byte> m)
    {
        if (m is [0xF0, 0x7E, _, 0x09, var gm, ..] && gm is 1 or 3) // GM y GM2
        {
            Reset();
            _drumBanks = gm == 3;
        }
        else if (m is [0xF0, 0x43, _, 0x4C, 0x00, 0x00, 0x7E, 0x00, ..]) // Yamaha XG
        {
            Reset();
            _drumBanks = true;
        }
        else if (m is [0xF0, 0x7F, _, 0x04, 0x01, _, var volume, ..]) _masterVolume = Square(volume);
        else if (m is [0xF0, 0x41, _, 0x42, 0x12, 0x40, var part, var address, var value, ..]) // Roland GS
        {
            if (part == 0x00 && address == 0x7F) Reset();
            else if (part == 0x00 && address == 0x04) _masterVolume = Square(value);
            else if (part >> 4 == 1 && address == 0x15) // canal de ritmo: los bloques van en el orden 10, 1-9, 11-16
            {
                int block = part & 0x0F;
                var c = _channels[block == 0 ? 9 : block <= 9 ? block - 1 : block];
                c.Drums = value != 0;
                SelectPreset(c);
            }
        }
    }

    static float Square(int value) => value / 127f * (value / 127f);

    void NoteOn(int channel, int key, int velocity)
    {
        var c = _channels[channel];
        if (c.Preset is not { } preset) return;
        foreach (var v in _voices) // la misma nota otra vez: la anterior se apaga
            if (v.Channel == channel && v.Key == key && !v.Releasing) v.Release();
        long age = ++_age;
        foreach (var region in preset.Regions)
        {
            if (!region.Matches(key, velocity)) continue;
            int exclusive = region[SfGen.ExclusiveClass];
            if (exclusive != 0) // charles abierto y cerrado: uno corta al otro
                foreach (var v in _voices)
                    if (v.Channel == channel && v.Exclusive == exclusive && v.Age != age) v.Choke();
            if (_voices.Count >= MaxVoices) Steal();
            var voice = _free.Count > 0 ? _free.Pop() : new SoundFontVoice();
            voice.Start(_font.Samples, region, channel, key, velocity, age);
            _voices.Add(voice);
        }
    }

    void NoteOff(int channel, int key)
    {
        foreach (var v in _voices)
            if (v.Channel == channel && v.Key == key && !v.Releasing) ReleaseOrHold(v, _channels[channel]);
    }

    static void ReleaseOrHold(SoundFontVoice v, Channel c)
    {
        if (c.Sustain) v.Held = true;
        else v.Release();
    }

    void ReleaseHeld(int channel)
    {
        foreach (var v in _voices)
            if (v.Channel == channel && v.Held) v.Release();
    }

    /// <summary>Sin voces libres: cae la más apagada de las que se están extinguiendo o, si no hay, la más antigua.</summary>
    void Steal()
    {
        int victim = 0;
        double best = double.MaxValue;
        for (int i = 0; i < _voices.Count; i++)
        {
            var v = _voices[i];
            double score = v.Releasing ? -v.EnvelopeDb : 1000.0 + v.Age;
            if (score < best) (best, victim) = (score, i);
        }
        RemoveVoice(victim);
    }

    void RemoveVoice(int index)
    {
        _free.Push(_voices[index]);
        _voices[index] = _voices[^1];
        _voices.RemoveAt(_voices.Count - 1);
    }

    #endregion

    public void RenderStereo(Span<float> left, Span<float> right, double startMs)
    {
        for (int at = 0; at < left.Length; at += ControlFrames)
        {
            if (_voices.Count > 0) _tail = 4 * AudioMixer.SampleRate / ControlFrames;
            else if (_tail == 0) return;
            else _tail--;

            int count = Math.Min(ControlFrames, left.Length - at);
            Span<float> dryL = _dryL.AsSpan(0, count), dryR = _dryR.AsSpan(0, count), reverb = _reverbIn.AsSpan(0, count), chorus = _chorusIn.AsSpan(0, count);
            dryL.Clear();
            dryR.Clear();
            reverb.Clear();
            chorus.Clear();
            for (int i = _voices.Count - 1; i >= 0; i--)
            {
                var voice = _voices[i];
                var c = _channels[voice.Channel];
                var settings = new SoundFontVoice.Settings(
                    Gain: MasterGain * _masterVolume * Square(c.Volume) * Square(c.Expression),
                    Pitch: c.Bend / 8192.0 * c.BendRange + (c.Drums ? 0 : c.CoarseTuning + c.FineTuning),
                    Vibrato: (c.Modulation + c.Pressure) / 127.0 * 0.5,
                    Pan: (c.Pan - 64) / 63.5f,
                    Reverb: c.Reverb / 127f * 0.2f,
                    Chorus: c.Chorus / 127f * 0.2f);
                if (!voice.Render(dryL, dryR, reverb, chorus, settings)) RemoveVoice(i);
            }
            _chorus.Process(chorus, dryL, dryR);
            _reverb.Process(reverb, dryL, dryR);
            for (int i = 0; i < count; i++)
            {
                left[at + i] += dryL[i];
                right[at + i] += dryR[i];
            }
        }
    }

    /// <summary>Reverberación de Schroeder-Moorer: ocho peines con amortiguación y cuatro pasatodo por canal.</summary>
    sealed class Reverb
    {
        static readonly int[] CombLengths = [1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617], AllPassLengths = [556, 441, 341, 225];
        const int Spread = 23;
        const float Feedback = 0.84f, Damping = 0.3f, InputGain = 0.03f, Wet = 1.5f;

        readonly Side _left = new(0), _right = new(Spread);

        sealed class Side(int spread)
        {
            readonly float[][] _combs = [.. CombLengths.Select(n => new float[n + spread])], _allPasses = [.. AllPassLengths.Select(n => new float[n + spread])];
            readonly int[] _combAt = new int[8], _allPassAt = new int[4];
            readonly float[] _store = new float[8];

            public float Process(float input)
            {
                float output = 0;
                for (int i = 0; i < _combs.Length; i++)
                {
                    var line = _combs[i];
                    ref int at = ref _combAt[i];
                    float v = line[at];
                    output += v;
                    _store[i] = v * (1 - Damping) + _store[i] * Damping + 1e-18f; // sin números desnormalizados, que son lentos
                    line[at] = input + _store[i] * Feedback;
                    if (++at == line.Length) at = 0;
                }
                for (int i = 0; i < _allPasses.Length; i++)
                {
                    var line = _allPasses[i];
                    ref int at = ref _allPassAt[i];
                    float v = line[at];
                    line[at] = output + v * 0.5f;
                    output = v - output;
                    if (++at == line.Length) at = 0;
                }
                return output;
            }
        }

        public void Process(ReadOnlySpan<float> input, Span<float> left, Span<float> right)
        {
            for (int i = 0; i < input.Length; i++)
            {
                float v = input[i] * InputGain;
                left[i] += _left.Process(v) * Wet;
                right[i] += _right.Process(v) * Wet;
            }
        }
    }

    /// <summary>Coro: dos retardos de unos 15 ms que oscilan en contrafase.</summary>
    sealed class Chorus
    {
        const int Size = 2048;
        readonly float[] _line = new float[Size];
        int _at;
        double _phase;

        public void Process(ReadOnlySpan<float> input, Span<float> left, Span<float> right)
        {
            double sweep = Math.Sin(_phase) * 130;
            _phase = (_phase + 2 * Math.PI * 0.4 * input.Length / AudioMixer.SampleRate) % (2 * Math.PI);
            double next = Math.Sin(_phase) * 130;
            for (int i = 0; i < input.Length; i++)
            {
                _line[_at] = input[i];
                double offset = sweep + (next - sweep) * i / input.Length;
                left[i] += Tap(660 + offset);
                right[i] += Tap(660 - offset);
                _at = (_at + 1) & (Size - 1);
            }
        }

        float Tap(double delay)
        {
            double position = _at - delay + Size;
            int i = (int)position;
            float t = (float)(position - i);
            return _line[i & (Size - 1)] * (1 - t) + _line[(i + 1) & (Size - 1)] * t;
        }
    }
}
