using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Emu.Hardware.Audio;

namespace Emu.App;

/// <summary>Capturas de pantalla e imágenes a partir de los píxeles del renderizador (0xAARRGGBB).</summary>
static class Screenshots
{
    public static BitmapSource ToBitmap(uint[] pixels, int width, int height)
    {
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    public static byte[] Png(BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>Miniatura 4:3 de <paramref name="width"/> píxeles, promediando (el texto se lee mejor que al saltar píxeles).</summary>
    public static uint[] Thumbnail(uint[] pixels, int srcW, int srcH, int width, out int height)
    {
        height = width * 3 / 4;
        var result = new uint[width * height];
        for (int y = 0; y < height; y++)
        {
            int y0 = y * srcH / height, y1 = Math.Max(y0 + 1, (y + 1) * srcH / height);
            for (int x = 0; x < width; x++)
            {
                int x0 = x * srcW / width, x1 = Math.Max(x0 + 1, (x + 1) * srcW / width);
                uint r = 0, g = 0, b = 0, n = 0;
                for (int sy = y0; sy < y1; sy++)
                    for (int sx = x0; sx < x1; sx++)
                    {
                        uint p = pixels[sy * srcW + sx];
                        r += (p >> 16) & 0xFF;
                        g += (p >> 8) & 0xFF;
                        b += p & 0xFF;
                        n++;
                    }
                result[y * width + x] = 0xFF000000 | (r / n) << 16 | (g / n) << 8 | (b / n);
            }
        }
        return result;
    }

    /// <summary>Escala al vecino más próximo a <paramref name="width"/>×<paramref name="height"/> (proporción 4:3 del monitor).</summary>
    public static uint[] Scale(uint[] pixels, int srcW, int srcH, int width, int height)
    {
        if (srcW == width && srcH == height) return pixels;
        var result = new uint[width * height];
        var columns = new int[width];
        for (int x = 0; x < width; x++) columns[x] = x * srcW / width;
        for (int y = 0; y < height; y++)
        {
            int row = y * srcH / height * srcW, at = y * width;
            for (int x = 0; x < width; x++) result[at + x] = pixels[row + columns[x]];
        }
        return result;
    }

    /// <summary>Ruta libre "<paramref name="stem"/>.ext", o con (2), (3)... si ya existe.</summary>
    public static string UniquePath(string folder, string stem, string extension)
    {
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, stem + extension);
        for (int n = 2; File.Exists(path); n++) path = Path.Combine(folder, $"{stem} ({n}){extension}");
        return path;
    }
}

/// <summary>Grabación del sonido de la máquina en WAV (PCM de 16 bits, estéreo, 44,1 kHz). Escribe en el hilo de emulación.</summary>
sealed class WavRecorder : IAudioTap, IDisposable
{
    readonly FileStream _file;
    readonly BinaryWriter _writer;
    readonly object _lock = new();
    long _frames;
    bool _closed;

    public WavRecorder(string path)
    {
        Path = path;
        _file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
        _writer = new BinaryWriter(_file);
        WriteHeader();
    }

    public string Path { get; }

    public TimeSpan Duration => TimeSpan.FromSeconds(_frames / (double)AudioMixer.SampleRate);

    void WriteHeader()
    {
        _file.Position = 0;
        long data = _frames * 4;
        _writer.Write("RIFF"u8);
        _writer.Write((uint)(36 + data));
        _writer.Write("WAVEfmt "u8);
        _writer.Write(16);
        _writer.Write((short)1);
        _writer.Write((short)2);
        _writer.Write(AudioMixer.SampleRate);
        _writer.Write(AudioMixer.SampleRate * 4);
        _writer.Write((short)4);
        _writer.Write((short)16);
        _writer.Write("data"u8);
        _writer.Write((uint)data);
    }

    public void Write(ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        lock (_lock)
        {
            if (_closed) return;
            for (int i = 0; i < left.Length; i++)
            {
                _writer.Write((short)Math.Clamp(left[i] * 32767, -32768, 32767));
                _writer.Write((short)Math.Clamp(right[i] * 32767, -32768, 32767));
            }
            _frames += left.Length;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_closed) return;
            _closed = true;
            WriteHeader();
            _writer.Dispose();
        }
    }
}

/// <summary>
/// Grabación de vídeo en AVI: imagen en Motion JPEG a 30 fotogramas por segundo y sonido PCM de 16 bits. El sonido
/// llega del mezclador (hilo de emulación) y marca el tiempo; las imágenes, de la pantalla (hilo de la interfaz), se
/// repiten o se saltan para seguirlo, así imagen y sonido quedan sincronizados aunque la ventana no dibuje a ritmo fijo.
/// Al pasar de ~1 GB (límite de los AVI clásicos) se sigue en otro fichero.
/// </summary>
sealed class AviRecorder : IAudioTap, IDisposable
{
    public const int Fps = 30;
    const long SplitBytes = 1_000_000_000;

    readonly object _lock = new();
    readonly string _stem, _folder;
    readonly List<(uint Id, uint Flags, uint Offset, uint Size)> _index = [];
    FileStream _file = null!;
    BinaryWriter _w = null!;
    long _moviStart, _framesPos, _videoLengthPos, _audioLengthPos;
    long _audioFrames, _videoFrames, _totalAudioFrames;
    int _part = 1, _maxChunk;
    bool _closed;

    public AviRecorder(string folder, string stem, int sourceWidth)
    {
        _folder = folder;
        _stem = stem;
        Width = Math.Clamp((sourceWidth + 15) / 16 * 16, 640, 1024);
        Height = Width * 3 / 4;
        Path = Screenshots.UniquePath(folder, stem, ".avi");
        Open(Path);
    }

    public string Path { get; private set; }
    public int Width { get; }
    public int Height { get; }

    public TimeSpan Duration => TimeSpan.FromSeconds(_totalAudioFrames / (double)AudioMixer.SampleRate);

    void Open(string path)
    {
        _file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
        _w = new BinaryWriter(_file);
        _index.Clear();
        _audioFrames = _videoFrames = 0;
        _maxChunk = 0;

        Fourcc("RIFF"); _w.Write(0); Fourcc("AVI ");
        long hdrl = BeginList("hdrl");
        Fourcc("avih"); _w.Write(56);
        _w.Write(1_000_000 / Fps);            // µs por fotograma
        _w.Write(Width * Height * 3 * Fps);   // bytes por segundo (aproximado)
        _w.Write(0);
        _w.Write(0x110);                      // AVIF_HASINDEX | AVIF_ISINTERLEAVED
        _framesPos = _file.Position; _w.Write(0);
        _w.Write(0);
        _w.Write(2);                          // vídeo y sonido
        _w.Write(1 << 20);
        _w.Write(Width); _w.Write(Height);
        _w.Write(0); _w.Write(0); _w.Write(0); _w.Write(0);

        long video = BeginList("strl");
        Fourcc("strh"); _w.Write(56);
        Fourcc("vids"); Fourcc("MJPG");
        _w.Write(0); _w.Write((short)0); _w.Write((short)0); _w.Write(0);
        _w.Write(1); _w.Write(Fps); _w.Write(0);
        _videoLengthPos = _file.Position; _w.Write(0);
        _w.Write(1 << 20); _w.Write(-1); _w.Write(0);
        _w.Write((short)0); _w.Write((short)0); _w.Write((short)Width); _w.Write((short)Height);
        Fourcc("strf"); _w.Write(40);
        _w.Write(40); _w.Write(Width); _w.Write(Height); _w.Write((short)1); _w.Write((short)24);
        Fourcc("MJPG"); _w.Write(Width * Height * 3); _w.Write(0); _w.Write(0); _w.Write(0); _w.Write(0);
        EndList(video);

        long audio = BeginList("strl");
        Fourcc("strh"); _w.Write(56);
        Fourcc("auds"); _w.Write(0);
        _w.Write(0); _w.Write((short)0); _w.Write((short)0); _w.Write(0);
        _w.Write(4); _w.Write(AudioMixer.SampleRate * 4); _w.Write(0); // escala = alineación, tasa = bytes/s
        _audioLengthPos = _file.Position; _w.Write(0);
        _w.Write(AudioMixer.SampleRate); _w.Write(-1); _w.Write(4);
        _w.Write(0L);
        Fourcc("strf"); _w.Write(18);
        _w.Write((short)1); _w.Write((short)2); _w.Write(AudioMixer.SampleRate); _w.Write(AudioMixer.SampleRate * 4);
        _w.Write((short)4); _w.Write((short)16); _w.Write((short)0);
        EndList(audio);
        EndList(hdrl);

        BeginList("movi");
        _moviStart = _file.Position - 4; // los desplazamientos del índice cuentan desde "movi"
    }

    void Fourcc(string code) => _w.Write(Encoding.ASCII.GetBytes(code));

    long BeginList(string type)
    {
        Fourcc("LIST");
        long sizeAt = _file.Position;
        _w.Write(0);
        Fourcc(type);
        return sizeAt;
    }

    void EndList(long sizeAt)
    {
        long end = _file.Position;
        _file.Position = sizeAt;
        _w.Write((uint)(end - sizeAt - 4));
        _file.Position = end;
    }

    void Chunk(string id, ReadOnlySpan<byte> data, bool keyFrame)
    {
        uint offset = (uint)(_file.Position - _moviStart);
        Fourcc(id);
        _w.Write(data.Length);
        _w.Write(data);
        if ((data.Length & 1) != 0) _w.Write((byte)0);
        _index.Add((BitConverter.ToUInt32(Encoding.ASCII.GetBytes(id)), keyFrame ? 0x10u : 0u, offset, (uint)data.Length));
        _maxChunk = Math.Max(_maxChunk, data.Length);
    }

    // El mezclador entrega bloques pequeños (cada 2 ms): se juntan en trozos de un fotograma para no llenar el índice
    readonly MemoryStream _pcm = new();
    const int AudioChunkFrames = AudioMixer.SampleRate / Fps;

    public void Write(ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        lock (_lock)
        {
            if (_closed) return;
            Span<byte> sample = stackalloc byte[4];
            for (int i = 0; i < left.Length; i++)
            {
                BitConverter.TryWriteBytes(sample, (short)Math.Clamp(left[i] * 32767, -32768, 32767));
                BitConverter.TryWriteBytes(sample[2..], (short)Math.Clamp(right[i] * 32767, -32768, 32767));
                _pcm.Write(sample);
            }
            _audioFrames += left.Length;
            _totalAudioFrames += left.Length;
            if (_pcm.Length >= AudioChunkFrames * 4) FlushAudio();
        }
    }

    void FlushAudio()
    {
        if (_pcm.Length == 0) return;
        Chunk("01wb", _pcm.GetBuffer().AsSpan(0, (int)_pcm.Length), keyFrame: true);
        _pcm.SetLength(0);
    }

    /// <summary>
    /// Hilo de la interfaz: la imagen actual. Se añade las veces que haga falta para seguir al sonido (ninguna si la
    /// imagen va por delante).
    /// </summary>
    public void AddFrame(uint[] pixels, int width, int height)
    {
        int needed;
        lock (_lock)
        {
            if (_closed) return;
            long target = _audioFrames * Fps / AudioMixer.SampleRate + 1;
            needed = (int)Math.Min(target - _videoFrames, Fps); // tras un parón, como mucho un segundo de repetición
        }
        if (needed <= 0) return;

        var scaled = Screenshots.Scale(pixels, width, height, Width, Height);
        var bitmap = BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgr32, null, scaled, Width * 4);
        var encoder = new JpegBitmapEncoder { QualityLevel = 88 };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var jpeg = new MemoryStream();
        encoder.Save(jpeg);
        var data = jpeg.GetBuffer().AsSpan(0, (int)jpeg.Length).ToArray();

        lock (_lock)
        {
            if (_closed) return;
            for (int i = 0; i < needed; i++)
            {
                Chunk("00dc", data, keyFrame: true);
                _videoFrames++;
            }
            if (_file.Position - _moviStart > SplitBytes)
            {
                Finish();
                _part++;
                Path = Screenshots.UniquePath(_folder, T($"{_stem} - parte {_part}"), ".avi");
                Open(Path);
            }
        }
    }

    void Finish()
    {
        FlushAudio();
        EndList(_moviStart - 4);
        Fourcc("idx1");
        _w.Write(_index.Count * 16);
        foreach (var (id, flags, offset, size) in _index)
        {
            _w.Write(id); _w.Write(flags); _w.Write(offset); _w.Write(size);
        }
        long end = _file.Position;
        _file.Position = 4; _w.Write((uint)(end - 8));
        _file.Position = _framesPos; _w.Write((uint)_videoFrames);
        _file.Position = _videoLengthPos; _w.Write((uint)_videoFrames);
        _file.Position = _audioLengthPos; _w.Write((uint)_audioFrames);
        _w.Dispose();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_closed) return;
            _closed = true;
            Finish();
        }
    }
}
