namespace Emu.Hardware.Audio;

/// <summary>
/// Convierte el búfer circular del mezclador en bloques PCM estéreo de 16 bits para la salida de audio del anfitrión.
/// Lo usan la salida waveOut de la aplicación y la herramienta de diagnóstico, así ambas se comportan igual.
/// Cuenta los cortes (faltan muestras) y las muestras descartadas para limitar la latencia.
/// </summary>
public sealed class AudioPump
{
    public const int BufferSamples = AudioMixer.SampleRate / 50; // 20 ms (tramas: una muestra por canal)
    public const int MaxQueued = AudioMixer.SampleRate / 10;     // 100 ms en el búfer circular como mucho

    float _lastLeft, _lastRight;

    /// <summary>Búfer del mezclador de la máquina actual (null: silencio).</summary>
    public AudioRing? Source { get; set; }

    /// <summary>Volumen 0-1.</summary>
    public float Volume { get; set; } = 0.8f;

    public bool Muted { get; set; }

    /// <summary>Bloques a los que les faltaron muestras.</summary>
    public int Underruns { get; private set; }

    /// <summary>Tramas que faltaron en total (rellenadas).</summary>
    public long MissingSamples { get; private set; }

    /// <summary>Tramas descartadas porque la emulación iba por delante.</summary>
    public long DroppedSamples { get; private set; }

    /// <summary>
    /// Rellena <paramref name="pcm"/> (intercalado: <see cref="BufferSamples"/> tramas, el doble de valores) con lo que
    /// haya en <see cref="Source"/>. <paramref name="scratch"/> debe ser igual de largo.
    /// </summary>
    public void Fill(short[] pcm, float[] scratch)
    {
        int frames = pcm.Length / 2, got = 0;
        if (Source is { } ring)
        {
            DroppedSamples += ring.Trim(MaxQueued);
            got = ring.Read(scratch.AsSpan(0, pcm.Length));
            if (got < frames)
            {
                Underruns++;
                MissingSamples += frames - got;
            }
        }
        // Si faltan muestras, la última se apaga poco a poco (sin chasquido)
        if (got > 0)
        {
            _lastLeft = scratch[got * 2 - 2];
            _lastRight = scratch[got * 2 - 1];
        }
        for (int i = got; i < frames; i++)
        {
            _lastLeft *= 0.995f;
            _lastRight *= 0.995f;
            scratch[i * 2] = _lastLeft;
            scratch[i * 2 + 1] = _lastRight;
        }

        float gain = Muted ? 0 : Volume * 32767;
        for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)Math.Clamp(scratch[i] * gain, -32768, 32767);
    }
}
