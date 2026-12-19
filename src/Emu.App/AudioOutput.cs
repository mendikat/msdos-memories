using System.Runtime.InteropServices;
using Emu.Hardware.Audio;

namespace Emu.App;

/// <summary>
/// Salida de sonido por waveOut (winmm): 16 bits, estéreo, 44,1 kHz, con varios búferes en cola. Un hilo propio
/// los rellena desde el búfer circular del mezclador de la máquina con <see cref="AudioPump"/>.
/// </summary>
sealed class AudioOutput : IDisposable
{
    const int BufferCount = 4;
    const int BufferValues = AudioPump.BufferSamples * 2; // estéreo intercalado

    readonly IntPtr _device;
    readonly IntPtr[] _headers = new IntPtr[BufferCount];
    readonly IntPtr[] _data = new IntPtr[BufferCount];
    readonly float[] _scratch = new float[BufferValues];
    readonly short[] _pcm = new short[BufferValues];
    readonly Thread? _thread;
    volatile bool _stop;

    public AudioPump Pump { get; } = new();

    /// <summary>Búfer del mezclador de la máquina actual (null: silencio).</summary>
    public AudioRing? Source { get => Pump.Source; set => Pump.Source = value; }

    /// <summary>Volumen 0-1.</summary>
    public float Volume { get => Pump.Volume; set => Pump.Volume = value; }

    public bool Muted { get => Pump.Muted; set => Pump.Muted = value; }

    /// <summary>Motivo por el que no hay sonido (null si funciona).</summary>
    public string? Error { get; }

    public AudioOutput()
    {
        var format = new WaveFormatEx
        {
            wFormatTag = 1, // PCM
            nChannels = 2,
            nSamplesPerSec = AudioMixer.SampleRate,
            wBitsPerSample = 16,
            nBlockAlign = 4,
            nAvgBytesPerSec = AudioMixer.SampleRate * 4,
        };
        int result = waveOutOpen(out _device, WaveMapper, ref format, IntPtr.Zero, IntPtr.Zero, 0);
        if (result != 0)
        {
            Error = T($"No hay salida de sonido (waveOutOpen: {result}).");
            _device = IntPtr.Zero;
            return;
        }

        int headerSize = Marshal.SizeOf<WaveHdr>();
        for (int i = 0; i < BufferCount; i++)
        {
            _data[i] = Marshal.AllocHGlobal(BufferValues * 2);
            _headers[i] = Marshal.AllocHGlobal(headerSize);
            Marshal.StructureToPtr(new WaveHdr { lpData = _data[i], dwBufferLength = BufferValues * 2 }, _headers[i], false);
            waveOutPrepareHeader(_device, _headers[i], headerSize);
            Marshal.WriteInt32(_headers[i], FlagsOffset, Marshal.ReadInt32(_headers[i], FlagsOffset) | WhdrDone);
        }
        _thread = new Thread(Loop) { IsBackground = true, Name = "Audio", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    static readonly int FlagsOffset = (int)Marshal.OffsetOf<WaveHdr>(nameof(WaveHdr.dwFlags));

    void Loop()
    {
        int headerSize = Marshal.SizeOf<WaveHdr>();
        while (!_stop)
        {
            bool wrote = false;
            for (int i = 0; i < BufferCount; i++)
            {
                if ((Marshal.ReadInt32(_headers[i], FlagsOffset) & WhdrDone) == 0) continue;
                // Quedan otros búferes en cola: se puede esperar unos ms a que la emulación complete uno entero
                for (int wait = 0; wait < 6 && Source is { } r && r.Count < AudioPump.BufferSamples && !_stop; wait++) Thread.Sleep(2);
                Pump.Fill(_pcm, _scratch);
                Marshal.Copy(_pcm, 0, _data[i], BufferValues);
                Marshal.WriteInt32(_headers[i], FlagsOffset, Marshal.ReadInt32(_headers[i], FlagsOffset) & ~WhdrDone);
                waveOutWrite(_device, _headers[i], headerSize);
                wrote = true;
            }
            if (!wrote) Thread.Sleep(4);
        }
    }

    public void Dispose()
    {
        _stop = true;
        _thread?.Join(500);
        if (_device == IntPtr.Zero) return;
        waveOutReset(_device);
        int headerSize = Marshal.SizeOf<WaveHdr>();
        for (int i = 0; i < BufferCount; i++)
        {
            waveOutUnprepareHeader(_device, _headers[i], headerSize);
            Marshal.FreeHGlobal(_headers[i]);
            Marshal.FreeHGlobal(_data[i]);
        }
        waveOutClose(_device);
    }

    #region winmm

    const int WaveMapper = -1;
    const int WhdrDone = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public int nSamplesPerSec;
        public int nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WaveHdr
    {
        public IntPtr lpData;
        public int dwBufferLength;
        public int dwBytesRecorded;
        public IntPtr dwUser;
        public int dwFlags;
        public int dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll")] static extern int waveOutOpen(out IntPtr hwo, int deviceId, ref WaveFormatEx format, IntPtr callback, IntPtr instance, int flags);
    [DllImport("winmm.dll")] static extern int waveOutPrepareHeader(IntPtr hwo, IntPtr header, int size);
    [DllImport("winmm.dll")] static extern int waveOutUnprepareHeader(IntPtr hwo, IntPtr header, int size);
    [DllImport("winmm.dll")] static extern int waveOutWrite(IntPtr hwo, IntPtr header, int size);
    [DllImport("winmm.dll")] static extern int waveOutReset(IntPtr hwo);
    [DllImport("winmm.dll")] static extern int waveOutClose(IntPtr hwo);

    #endregion
}
