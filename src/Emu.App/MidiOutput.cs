using System.Runtime.InteropServices;
using Emu.Hardware.Audio;

namespace Emu.App;

/// <summary>
/// Música MIDI del MPU-401 emulado por el sintetizador de Windows (el asignador MIDI de winmm, normalmente
/// «Microsoft GS Wavetable Synth»). El volumen se aplica a la velocidad de las notas; en silencio no suenan notas nuevas.
/// </summary>
sealed class MidiOutput : IMidiOutput, IDisposable
{
    const uint MidiMapper = uint.MaxValue;
    const int MhdrDone = 1;

    readonly object _lock = new();
    IntPtr _device;
    float _volume = 1;
    bool _muted;

    /// <summary>Motivo por el que no hay música MIDI (null si funciona).</summary>
    public string? Error { get; private set; }

    /// <summary>Dispositivo abierto: su nombre, o null para el asignador MIDI de Windows.</summary>
    public string? DeviceName { get; private set; }

    public MidiOutput() => Open(null);

    /// <summary>Nombres de los dispositivos de salida MIDI de Windows (sintetizadores y puertos).</summary>
    public static IReadOnlyList<string> Devices()
    {
        var names = new List<string>();
        uint count = midiOutGetNumDevs();
        for (uint i = 0; i < count; i++)
            if (midiOutGetDevCaps((UIntPtr)i, out var caps, (uint)Marshal.SizeOf<MidiOutCaps>()) == 0) names.Add(caps.szPname);
        return names;
    }

    /// <summary>
    /// Abre el dispositivo llamado <paramref name="name"/> (null: el asignador MIDI). Si ya no existe se usa el asignador
    /// y queda anotado en <see cref="Error"/>.
    /// </summary>
    public void Open(string? name)
    {
        lock (_lock)
        {
            if (_device != IntPtr.Zero)
            {
                midiOutReset(_device);
                midiOutClose(_device);
                _device = IntPtr.Zero;
            }
            Error = null;
            uint id = MidiMapper;
            if (name != null)
            {
                int index = Devices().ToList().IndexOf(name);
                if (index >= 0) id = (uint)index;
                else Error = T($"No está el dispositivo MIDI «{name}»: se usa el de Windows.");
            }
            int result = midiOutOpen(out _device, id, IntPtr.Zero, IntPtr.Zero, 0);
            if (result != 0)
            {
                _device = IntPtr.Zero;
                Error = T($"No se pudo abrir el dispositivo MIDI {(id == MidiMapper ? T("de Windows") : $"«{name}»")} (error {result}).");
            }
            DeviceName = id == MidiMapper ? null : name;
        }
    }

    /// <summary>Volumen 0-1.</summary>
    public float Volume
    {
        get => _volume;
        set => _volume = Math.Clamp(value, 0, 1);
    }

    public bool Muted
    {
        get => _muted;
        set
        {
            if (value && !_muted) Silence();
            _muted = value;
        }
    }

    public void Send(uint message)
    {
        if (_device == IntPtr.Zero) return;
        if ((message & 0xF0) == 0x90 && (message >> 16 & 0x7F) != 0)
        {
            if (_muted) return;
            uint velocity = (uint)Math.Max(1, MathF.Round((message >> 16 & 0x7F) * _volume));
            message = message & 0xFFFF | velocity << 16;
        }
        lock (_lock)
            if (_device != IntPtr.Zero) midiOutShortMsg(_device, message);
    }

    public void SendSysEx(ReadOnlySpan<byte> message)
    {
        if (_device == IntPtr.Zero || message.Length < 2) return;
        int headerSize = Marshal.SizeOf<MidiHeader>();
        IntPtr data = Marshal.AllocHGlobal(message.Length);
        IntPtr header = Marshal.AllocHGlobal(headerSize);
        try
        {
            Marshal.Copy(message.ToArray(), 0, data, message.Length);
            Marshal.StructureToPtr(new MidiHeader { lpData = data, dwBufferLength = (uint)message.Length, dwReserved = new IntPtr[8] }, header, false);
            lock (_lock)
            {
                if (_device == IntPtr.Zero) return;
                if (midiOutPrepareHeader(_device, header, headerSize) != 0) return;
                if (midiOutLongMsg(_device, header, headerSize) == 0)
                {
                    // El envío es casi inmediato con el sintetizador de software; se espera a que acabe para liberar el búfer
                    for (int i = 0; i < 200 && (Marshal.PtrToStructure<MidiHeader>(header).dwFlags & MhdrDone) == 0; i++)
                        Thread.Sleep(1);
                }
                midiOutUnprepareHeader(_device, header, headerSize);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(header);
            Marshal.FreeHGlobal(data);
        }
    }

    /// <summary>Corta todas las notas (al pausar, silenciar o apagar la máquina).</summary>
    public void Silence()
    {
        if (_device == IntPtr.Zero) return;
        lock (_lock)
        {
            for (uint channel = 0; channel < 16; channel++)
            {
                midiOutShortMsg(_device, 0xB0 | channel | 64u << 8);  // pedal de resonancia suelto
                midiOutShortMsg(_device, 0xB0 | channel | 123u << 8); // todas las notas fuera
                midiOutShortMsg(_device, 0xB0 | channel | 120u << 8); // todo el sonido fuera
            }
        }
    }

    /// <summary>Deja el sintetizador como al encender (al cambiar de máquina).</summary>
    public void Reset()
    {
        if (_device == IntPtr.Zero) return;
        lock (_lock) midiOutReset(_device);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_device == IntPtr.Zero) return;
            midiOutReset(_device);
            midiOutClose(_device);
            _device = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MidiHeader
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public IntPtr lpNext;
        public IntPtr reserved;
        public uint dwOffset;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public IntPtr[] dwReserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MidiOutCaps
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname;
        public ushort wTechnology;
        public ushort wVoices;
        public ushort wNotes;
        public ushort wChannelMask;
        public uint dwSupport;
    }

    [DllImport("winmm.dll")] static extern uint midiOutGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode, EntryPoint = "midiOutGetDevCapsW")]
    static extern int midiOutGetDevCaps(UIntPtr deviceId, out MidiOutCaps caps, uint size);
    [DllImport("winmm.dll")] static extern int midiOutOpen(out IntPtr handle, uint deviceId, IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] static extern int midiOutShortMsg(IntPtr handle, uint message);
    [DllImport("winmm.dll")] static extern int midiOutPrepareHeader(IntPtr handle, IntPtr header, int size);
    [DllImport("winmm.dll")] static extern int midiOutUnprepareHeader(IntPtr handle, IntPtr header, int size);
    [DllImport("winmm.dll")] static extern int midiOutLongMsg(IntPtr handle, IntPtr header, int size);
    [DllImport("winmm.dll")] static extern int midiOutReset(IntPtr handle);
    [DllImport("winmm.dll")] static extern int midiOutClose(IntPtr handle);
}
