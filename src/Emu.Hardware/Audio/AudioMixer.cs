namespace Emu.Hardware.Audio;

/// <summary>Fuente de sonido mono que el mezclador consulta, siempre desde el hilo de emulación.</summary>
public interface ISoundSource
{
    /// <summary>
    /// Suma a <paramref name="buffer"/> las muestras (mono, ±1) a partir del instante <paramref name="startMs"/>
    /// en milisegundos emulados; cada muestra dura 1000 / <see cref="AudioMixer.SampleRate"/> ms.
    /// </summary>
    void Render(Span<float> buffer, double startMs);
}

/// <summary>Fuente de sonido estéreo (Sound Blaster Pro/16, OPL3).</summary>
public interface IStereoSoundSource
{
    /// <summary>Como <see cref="ISoundSource.Render"/>, con un búfer por canal (izquierdo y derecho, de igual longitud).</summary>
    void RenderStereo(Span<float> left, Span<float> right, double startMs);
}

/// <summary>Recibe una copia de todo lo que genera el mezclador (grabación de sonido o de vídeo). Hilo de emulación.</summary>
public interface IAudioTap
{
    /// <summary>Muestras estéreo (±1) recién mezcladas, de igual longitud por canal.</summary>
    void Write(ReadOnlySpan<float> left, ReadOnlySpan<float> right);
}

/// <summary>
/// Mezcla las fuentes de sonido de la máquina sincronizadas con el tiempo emulado. Los dispositivos llaman a
/// <see cref="Sync"/> antes de cambiar su estado, así cada muestra se genera con el estado que tenía en su
/// instante. Las muestras (estéreo) van a un búfer circular que vacía la salida de audio del anfitrión desde su hilo.
/// </summary>
public sealed class AudioMixer
{
    public const int SampleRate = 44_100;
    const double MsPerSample = 1000.0 / SampleRate;
    const int Block = 1024;

    readonly Func<double> _nowMs;
    readonly List<ISoundSource> _mono = [];
    readonly List<IStereoSoundSource> _stereo = [];
    readonly float[] _center = new float[Block], _left = new float[Block], _right = new float[Block];
    long _rendered;

    public AudioMixer(Func<double> nowMs) => _nowMs = nowMs;

    /// <summary>Muestras pendientes de reproducir (las lee el hilo de audio del anfitrión).</summary>
    public AudioRing Output { get; } = new(SampleRate); // 1 s

    /// <summary>Copia de la salida para grabarla (no se guarda en las instantáneas). Cambiarla en el hilo de emulación.</summary>
    public IAudioTap? Tap
    {
        get => _tap;
        set => _tap = value;
    }
    [NonSerialized] IAudioTap? _tap;

    /// <summary>
    /// Fuente que no es de la máquina (el sintetizador MIDI): no se guarda en las instantáneas. Cambiarla en el hilo de emulación.
    /// </summary>
    public IStereoSoundSource? External
    {
        get => _external;
        set => _external = value;
    }
    [NonSerialized] IStereoSoundSource? _external;

    /// <summary>Muestras generadas desde el encendido.</summary>
    public long SamplesRendered => _rendered;

    /// <summary>Añade una fuente; si es estéreo se mezcla por canales, si no, igual en los dos.</summary>
    public void Add(object source)
    {
        if (source is IStereoSoundSource stereo) _stereo.Add(stereo);
        else if (source is ISoundSource mono) _mono.Add(mono);
        else throw new ArgumentException("No es una fuente de sonido.", nameof(source));
    }

    /// <summary>Genera las muestras que faltan hasta el instante emulado actual.</summary>
    public void Sync()
    {
        long target = (long)(_nowMs() / MsPerSample);
        while (_rendered < target)
        {
            int count = (int)Math.Min(target - _rendered, Block);
            Span<float> center = _center.AsSpan(0, count), left = _left.AsSpan(0, count), right = _right.AsSpan(0, count);
            center.Clear();
            left.Clear();
            right.Clear();
            double startMs = _rendered * MsPerSample;
            foreach (var source in _mono) source.Render(center, startMs);
            foreach (var source in _stereo) source.RenderStereo(left, right, startMs);
            _external?.RenderStereo(left, right, startMs);
            for (int i = 0; i < count; i++)
            {
                left[i] = Math.Clamp(left[i] + center[i], -1f, 1f);
                right[i] = Math.Clamp(right[i] + center[i], -1f, 1f);
            }
            Output.Write(left, right);
            _tap?.Write(left, right);
            _rendered += count;
        }
    }
}

/// <summary>
/// Búfer circular de muestras estéreo (intercaladas: izquierda, derecha) con un productor (emulación) y un
/// consumidor (audio). Si se llena, descarta lo más antiguo. Las cuentas son de muestras por canal (tramas).
/// </summary>
public sealed class AudioRing(int frames)
{
    readonly float[] _data = new float[frames * 2];
    readonly object _lock = new();
    int _read, _count; // en tramas

    int Capacity => _data.Length / 2;

    public int Count { get { lock (_lock) return _count; } }

    public void Write(ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        lock (_lock)
        {
            for (int i = 0; i < left.Length; i++)
            {
                int write = (_read + _count) % Capacity;
                _data[write * 2] = left[i];
                _data[write * 2 + 1] = right[i];
                if (_count < Capacity) _count++;
                else _read = (_read + 1) % Capacity;
            }
        }
    }

    /// <summary>Lee hasta <c>destination.Length / 2</c> tramas intercaladas; devuelve cuántas había.</summary>
    public int Read(Span<float> destination)
    {
        lock (_lock)
        {
            int n = Math.Min(destination.Length / 2, _count);
            for (int i = 0; i < n; i++)
            {
                int at = (_read + i) % Capacity;
                destination[i * 2] = _data[at * 2];
                destination[i * 2 + 1] = _data[at * 2 + 1];
            }
            _read = (_read + n) % Capacity;
            _count -= n;
            return n;
        }
    }

    /// <summary>Vacía el búfer en mono (media de los dos canales), para análisis y pruebas.</summary>
    public float[] DrainMono()
    {
        var stereo = new float[Count * 2];
        int frames = Read(stereo);
        var mono = new float[frames];
        for (int i = 0; i < frames; i++) mono[i] = (stereo[i * 2] + stereo[i * 2 + 1]) * 0.5f;
        return mono;
    }

    /// <summary>Descarta las tramas más antiguas hasta dejar como mucho <paramref name="keep"/> (para limitar la latencia).</summary>
    public int Trim(int keep)
    {
        lock (_lock)
        {
            if (_count <= keep) return 0;
            int dropped = _count - keep;
            _read = (_read + dropped) % Capacity;
            _count = keep;
            return dropped;
        }
    }

    public void Clear()
    {
        lock (_lock) _read = _count = 0;
    }
}
