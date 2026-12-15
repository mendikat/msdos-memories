namespace Emu.Hardware.Audio;

/// <summary>Voz del <see cref="SoundFontSynth"/>: una zona de la SoundFont sonando a una nota.</summary>
sealed class SoundFontVoice
{
    const double SilenceDb = 96;

    /// <summary>Estado del canal MIDI que afecta a la voz mientras suena (alturas en semitonos; panorama, de -1 a 1).</summary>
    public readonly record struct Settings(float Gain, double Pitch, double Vibrato, float Pan, float Reverb, float Chorus);

    short[] _data = [];
    SfRegion _region = null!;
    double _position, _baseStep, _time;
    int _end, _loopStart, _loopEnd;
    bool _loops, _loopUntilRelease;
    Envelope _volume, _modulation;
    double _attenuationDb;
    float _pan, _gainL, _gainR;
    bool _first;
    double _cutoff, _q;
    double _b0, _b1, _a1, _a2, _x1, _x2, _y1, _y2;

    public int Channel { get; private set; }
    public int Key { get; private set; }
    public int Exclusive { get; private set; }

    /// <summary>Número de la nota que la encendió: la mayor es la más reciente.</summary>
    public long Age { get; private set; }

    /// <summary>La tecla ya está suelta, pero el pedal la mantiene.</summary>
    public bool Held { get; set; }
    public bool Releasing { get; private set; }

    /// <summary>Decibelios que ha bajado la envolvente de volumen.</summary>
    public double EnvelopeDb => (1 - _volume.Level) * SilenceDb;

    public void Start(short[] data, SfRegion r, int channel, int key, int velocity, long age)
    {
        (_data, _region, Channel, Key, Age) = (data, r, channel, key, age);
        Held = Releasing = false;
        Exclusive = r[SfGen.ExclusiveClass];
        if (r[SfGen.KeyNumber] >= 0) key = r[SfGen.KeyNumber];
        if (r[SfGen.Velocity] > 0) velocity = r[SfGen.Velocity];

        var s = r.Sample;
        int Place(int position, SfGen fine, SfGen coarse) => Math.Clamp(position + r[fine] + r[coarse] * 32768, 0, data.Length);
        _position = Place(s.Start, SfGen.StartOffset, SfGen.StartCoarse);
        _end = Place(s.End, SfGen.EndOffset, SfGen.EndCoarse);
        _loopStart = Place(s.LoopStart, SfGen.LoopStartOffset, SfGen.LoopStartCoarse);
        _loopEnd = Place(s.LoopEnd, SfGen.LoopEndOffset, SfGen.LoopEndCoarse);
        int mode = r[SfGen.SampleModes] & 3;
        _loops = mode is 1 or 3 && _loopEnd > _loopStart + 1;
        _loopUntilRelease = mode == 3;

        int root = r[SfGen.RootKey] is >= 0 and <= 127 ? r[SfGen.RootKey] : s.RootKey;
        double semitones = (key - root) * r[SfGen.ScaleTuning] / 100.0 + r[SfGen.CoarseTune] + (r[SfGen.FineTune] + s.Correction) / 100.0;
        _baseStep = (double)s.Rate / AudioMixer.SampleRate * Math.Pow(2, semitones / 12);

        // La atenuación del banco se aplica al 40 %, como hacían las tarjetas para las que se crearon
        _attenuationDb = Math.Max(0, r[SfGen.Attenuation] / 10.0 * 0.4) + 40 * Math.Log10(127.0 / velocity);
        _pan = Math.Clamp(r[SfGen.Pan] / 500f, -1, 1);
        _volume.Start(r, key, volume: true);
        _modulation.Start(r, key, volume: false);
        _time = 0;
        _first = true;
        _cutoff = -1;
        _q = Math.Pow(10, (Math.Clamp(r[SfGen.FilterQ], 0, 960) / 10.0 - 3.01) / 20); // 0 cB: filtro sin pico
        _x1 = _x2 = _y1 = _y2 = 0;
    }

    public void Release()
    {
        Held = false;
        Releasing = true;
        _volume.Release(volume: true);
        _modulation.Release(volume: false);
        if (_loopUntilRelease) _loops = false;
    }

    /// <summary>Corte rápido, sin chasquido.</summary>
    public void Choke()
    {
        Release();
        _volume.Choke();
    }

    static double Triangle(double cycles)
    {
        double t = cycles - Math.Floor(cycles);
        return t < 0.25 ? t * 4 : t < 0.75 ? 2 - t * 4 : t * 4 - 4;
    }

    double Lfo(SfGen delay, SfGen frequency)
    {
        double t = _time - Math.Pow(2, _region[delay] / 1200.0);
        return t <= 0 ? 0 : Triangle(t * 8.176 * Math.Pow(2, _region[frequency] / 1200.0));
    }

    /// <summary>Suma un bloque corto con los parámetros fijos (la ganancia se interpola). False: la voz ha acabado.</summary>
    public bool Render(Span<float> left, Span<float> right, Span<float> reverb, Span<float> chorus, in Settings channel)
    {
        var r = _region;
        double seconds = (double)left.Length / AudioMixer.SampleRate;
        _volume.Advance(seconds);
        _modulation.Advance(seconds);
        _time += seconds;
        if (_volume.Finished) return false;

        double modLfo = r[SfGen.ModLfoToPitch] != 0 || r[SfGen.ModLfoToFilter] != 0 || r[SfGen.ModLfoToVolume] != 0
            ? Lfo(SfGen.ModLfoDelay, SfGen.ModLfoFrequency) : 0;
        double vibrato = r[SfGen.VibLfoToPitch] / 100.0 + channel.Vibrato;
        if (vibrato != 0) vibrato *= Lfo(SfGen.VibLfoDelay, SfGen.VibLfoFrequency);
        double pitch = channel.Pitch + vibrato + (modLfo * r[SfGen.ModLfoToPitch] + _modulation.Level * r[SfGen.ModEnvToPitch]) / 100.0;
        double step = _baseStep * (pitch == 0 ? 1 : Math.Pow(2, pitch / 12));

        double level = _volume.InAttack ? _volume.Level : _volume.Level <= 0 ? 0 : Math.Pow(10, -EnvelopeDb / 20);
        double db = _attenuationDb - modLfo * r[SfGen.ModLfoToVolume] / 10.0;
        float gain = (float)(Math.Pow(10, -db / 20) * level) * channel.Gain / 32768f;
        float angle = (Math.Clamp(_pan + channel.Pan, -1, 1) + 1) * MathF.PI / 4;
        float toL = gain * MathF.Cos(angle), toR = gain * MathF.Sin(angle);
        if (_first) // sin rampa en el primer bloque: un golpe de batería perdería el ataque
        {
            (_gainL, _gainR) = (toL, toR);
            _first = false;
        }
        float stepL = (toL - _gainL) / left.Length, stepR = (toR - _gainR) / left.Length;
        float sendReverb = Math.Clamp(channel.Reverb + r[SfGen.ReverbSend] / 1000f, 0, 1);
        float sendChorus = Math.Clamp(channel.Chorus + r[SfGen.ChorusSend] / 1000f, 0, 1);

        double cutoff = r[SfGen.FilterCutoff] + modLfo * r[SfGen.ModLfoToFilter] + _modulation.Level * r[SfGen.ModEnvToFilter];
        bool filter = cutoff < 13_500 || r[SfGen.FilterQ] > 0;
        if (filter) SetFilter(cutoff);

        for (int i = 0; i < left.Length; i++)
        {
            if (_loops)
            {
                if (_position >= _loopEnd) _position = _loopStart + (_position - _loopStart) % (_loopEnd - _loopStart);
            }
            else if (_position >= _end) return false;

            // Interpolación cúbica de Hermite entre cuatro muestras
            int at = (int)_position;
            float t = (float)(_position - at);
            float y0 = At(at - 1), y1 = At(at), y2 = At(at + 1), y3 = At(at + 2);
            float c1 = 0.5f * (y2 - y0), c2 = y0 - 2.5f * y1 + 2 * y2 - 0.5f * y3, c3 = 0.5f * (y3 - y0) + 1.5f * (y1 - y2);
            double value = ((c3 * t + c2) * t + c1) * t + y1;
            _position += step;

            if (filter)
            {
                double y = _b0 * (value + _x2) + _b1 * _x1 - _a1 * _y1 - _a2 * _y2;
                (_x2, _x1, _y2, _y1) = (_x1, value, _y1, y);
                value = y;
            }
            _gainL += stepL;
            _gainR += stepR;
            float l = (float)value * _gainL, rr = (float)value * _gainR;
            left[i] += l;
            right[i] += rr;
            float mono = (l + rr) * 0.5f;
            reverb[i] += mono * sendReverb;
            chorus[i] += mono * sendChorus;
        }
        return true;
    }

    float At(int index)
    {
        if (_loops && index >= _loopEnd) index -= _loopEnd - _loopStart;
        return (uint)index < (uint)_data.Length ? _data[index] : 0;
    }

    void SetFilter(double cutoff)
    {
        cutoff = Math.Clamp(cutoff, 1500, 13_500);
        if (Math.Abs(cutoff - _cutoff) < 1) return;
        _cutoff = cutoff;
        double w = 2 * Math.PI * Math.Min(8.176 * Math.Pow(2, cutoff / 1200), AudioMixer.SampleRate * 0.45) / AudioMixer.SampleRate;
        double alpha = Math.Sin(w) / (2 * _q), cos = Math.Cos(w), a0 = 1 + alpha;
        double norm = 1 / Math.Sqrt(Math.Max(1, _q)); // con mucha resonancia se baja el conjunto, para que no sature
        _b1 = (1 - cos) / a0 * norm;
        _b0 = _b1 / 2;
        _a1 = -2 * cos / a0;
        _a2 = (1 - alpha) / a0;
    }

    /// <summary>Envolvente DAHDSR. La de volumen cae en línea recta en decibelios; la de modulación, en nivel.</summary>
    struct Envelope
    {
        double _delay, _attack, _hold, _decay, _sustain, _release, _time, _releaseFrom;
        bool _released;

        /// <summary>0-1. En la de volumen es amplitud durante el ataque y, después, la parte que queda de los 96 dB.</summary>
        public double Level { get; private set; }
        public bool InAttack { get; private set; }
        public readonly bool Finished => _released && Level <= 0;

        public void Start(SfRegion r, int key, bool volume)
        {
            this = default;
            int at = (int)(volume ? SfGen.VolEnvDelay : SfGen.ModEnvDelay);
            int keyAt = (int)(volume ? SfGen.KeyToVolEnvHold : SfGen.KeyToModEnvHold);
            _delay = Seconds(r.Gen[at]);
            _attack = Seconds(r.Gen[at + 1]);
            _hold = Seconds(r.Gen[at + 2] + r.Gen[keyAt] * (60 - key));
            _decay = Seconds(r.Gen[at + 3] + r.Gen[keyAt + 1] * (60 - key));
            _sustain = 1 - Math.Clamp(r.Gen[at + 4] / (volume ? SilenceDb * 10 : 1000.0), 0, 1);
            _release = Math.Max(Seconds(r.Gen[at + 5]), 0.005);
            InAttack = true;
        }

        static double Seconds(int timecents) => timecents <= -12_000 ? 0 : Math.Pow(2, Math.Min(timecents, 8000) / 1200.0);

        public void Release(bool volume)
        {
            if (_released) return;
            // Una nota soltada nada más pulsarla (batería, sobre todo) tiene que llegar a oírse
            if (InAttack && _delay + _attack < 0.02) Level = 1;
            // A medio subir, el ataque va en amplitud: se pasa a decibelios para que no dé un salto
            else if (volume && InAttack) Level = Level <= 0 ? 0 : Math.Max(0, 1 + 20 * Math.Log10(Level) / SilenceDb);
            InAttack = false;
            _released = true;
            _releaseFrom = Level;
            _time = 0;
        }

        public void Choke() => _release = 0.02;

        public void Advance(double seconds)
        {
            _time += seconds;
            if (_released)
            {
                Level = Math.Max(0, _releaseFrom - _time / _release);
                return;
            }
            double t = _time - _delay;
            InAttack = t < _attack;
            if (InAttack)
            {
                Level = Math.Max(0, t / _attack);
                return;
            }
            t -= _attack + _hold;
            Level = t < 0 ? 1 : _decay <= 0 ? _sustain : Math.Max(_sustain, 1 - t / _decay);
        }
    }
}
