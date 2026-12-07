using Emu.Core.Bus;

namespace Emu.Hardware;

/// <summary>
/// S3 Trio64 (86C764): la SVGA con acelerador 2D para la que hay controladores de Windows 3.x. Amplía la
/// <see cref="VgaDevice"/> con los registros extendidos del CRTC (CR2D-CR6F, protegidos por las claves de CR38/CR39)
/// y del secuenciador (SR08-SR1C), el cambio de banco de la ventana A0000h (CR35, CR51, CR6A), el búfer lineal
/// (CR58-CR5A), la dirección de inicio y el ancho de línea extendidos (CR31, CR51, CR69, CR43), el cursor por hardware
/// de 64 × 64 (CR45-CR4F) y el motor gráfico compatible con el 8514/A (puertos xxE8h, en S3Accelerator.cs).
/// La resolución y la profundidad de color las fija el BIOS al cambiar de modo (<see cref="VgaDevice.Svga"/>).
/// </summary>
public sealed partial class S3Trio64 : IIoDevice
{
    /// <summary>Dirección física del búfer lineal que programa el BIOS (CR59/CR5A).</summary>
    public const uint DefaultLinearAddress = 0xE0000000;

    readonly VgaDevice _vga;
    readonly MemoryBus _memory;
    readonly LinearWindow _window;
    uint _linearBase, _linearSize;
    int _startHigh;     // bits 16-20 de la dirección de inicio (CR31, CR51, CR69)
    int _bank;          // ventana A0000h en unidades de 64 KB
    readonly byte[] _cursorFore = new byte[4], _cursorBack = new byte[4];
    int _foreIndex, _backIndex;

    public S3Trio64(VgaDevice vga, MemoryBus memory)
    {
        _vga = vga;
        _memory = memory;
        _window = new LinearWindow(vga);
        vga.S3 = this;
        Sequencer[0x10] = 0x42; Sequencer[0x11] = 0x2B; // MCLK (PLL de memoria): ~60 MHz
        Sequencer[0x12] = 0x49; Sequencer[0x13] = 0x55; // VCLK
        ResetExtended();
    }

    byte[] Crtc => _vga.Crtc;
    byte[] Sequencer => _vga.Sequencer;

    /// <summary>Vuelve a los registros de un modo VGA estándar (lo hace el BIOS en cada cambio de modo).</summary>
    public void ResetExtended()
    {
        foreach (int r in new[] { 0x31, 0x32, 0x35, 0x3A, 0x43, 0x45, 0x50, 0x51, 0x53, 0x58, 0x67, 0x69, 0x6A })
            Crtc[r] = 0;
        Crtc[0x31] = 0x00;
        Crtc[0x32] = 0x00;
        Crtc[0x3A] = 0x05;
        Crtc[0x59] = (byte)(DefaultLinearAddress >> 24);
        Crtc[0x5A] = (byte)((DefaultLinearAddress >> 16) & 0xFF);
        _startHigh = 0;
        SetBank(0);
        UpdateLinearWindow();
        ResetAccelerator();
    }

    /// <summary>
    /// Programa los registros extendidos de un modo SVGA del BIOS: mapeo mejorado, ancho de línea, formato de píxel,
    /// ancho del motor gráfico y, si se pide, el búfer lineal (2 MB en <see cref="DefaultLinearAddress"/>).
    /// </summary>
    public void ProgramMode(SvgaMode mode, bool linear)
    {
        Crtc[0x31] = 0x09;             // banca activa, mapeo mejorado de 256 colores
        Crtc[0x3A] = 0x15;             // modo de 256 colores mejorado
        Crtc[0x0C] = Crtc[0x0D] = 0;
        _startHigh = 0;
        SetPitch(mode.BytesPerLine);
        Crtc[0x67] = mode.BitsPerPixel switch { 15 => 0x30, 16 => 0x50, 32 => 0xD0, _ => 0x00 };
        Crtc[0x50] = (byte)(mode.Width switch { 640 => 0x40, 800 => 0x80, 1152 => 0x01, 1280 => 0xC0, 1600 => 0x81, _ => 0x00 }
            | mode.BitsPerPixel switch { 15 or 16 => 0x10, 32 => 0x30, _ => 0x00 });
        Crtc[0x58] = (byte)(linear ? 0x12 : 0x00); // ventana lineal de 2 MB
        Crtc[0x59] = (byte)(DefaultLinearAddress >> 24);
        Crtc[0x5A] = (byte)((DefaultLinearAddress >> 16) & 0xFF);
        SetBank(0);
        UpdateLinearWindow();
        ResetAccelerator();
    }

    #region Geometría de la imagen

    /// <summary>Primer byte visible: CR0C/CR0D más los bits altos, en unidades de 4 bytes.</summary>
    public int DisplayStart => ((Crtc[0x0C] << 8 | Crtc[0x0D]) | _startHigh << 16) * 4;

    /// <summary>Bytes por línea: CR13 (y sus bits 8-9 en CR51 o el 8 en CR43), en unidades de 8 bytes.</summary>
    public int Pitch
    {
        get
        {
            int high = (Crtc[0x51] >> 4) & 3;
            if (high == 0 && (Crtc[0x43] & 0x04) != 0) high = 1;
            return (Crtc[0x13] | high << 8) * 8;
        }
    }

    public void SetDisplayStart(int bytes)
    {
        int dwords = bytes / 4;
        Crtc[0x0C] = (byte)(dwords >> 8);
        Crtc[0x0D] = (byte)dwords;
        _startHigh = (dwords >> 16) & 0x1F;
        Crtc[0x69] = (byte)_startHigh;
        Crtc[0x31] = (byte)(Crtc[0x31] & ~0x30 | (_startHigh & 3) << 4);
        Crtc[0x51] = (byte)(Crtc[0x51] & ~0x03 | (_startHigh >> 2) & 3);
    }

    public void SetPitch(int bytes)
    {
        int units = bytes / 8;
        Crtc[0x13] = (byte)units;
        Crtc[0x51] = (byte)(Crtc[0x51] & ~0x30 | ((units >> 8) & 3) << 4);
        Crtc[0x43] = (byte)(Crtc[0x43] & ~0x04);
    }

    #endregion

    #region Cursor por hardware

    /// <summary>Cursor de 64 × 64 activo (CR45 bit 0).</summary>
    public bool CursorEnabled => (Crtc[0x45] & 0x01) != 0;

    public int CursorX => (Crtc[0x46] & 0x07) << 8 | Crtc[0x47];
    public int CursorY => (Crtc[0x48] & 0x07) << 8 | Crtc[0x49];

    /// <summary>Dirección de la imagen del cursor en la memoria de vídeo (en unidades de 1 KB).</summary>
    public int CursorAddress => ((Crtc[0x4C] & 0x0F) << 8 | Crtc[0x4D]) * 1024;

    public int CursorOffsetX => Crtc[0x4E] & 0x3F;
    public int CursorOffsetY => Crtc[0x4F] & 0x3F;

    /// <summary>Colores del cursor (pila de CR4A/CR4B: un byte por cada 8 bits de color, el primero el bajo).</summary>
    public uint CursorForeground => BitConverter.ToUInt32(_cursorFore);
    public uint CursorBackground => BitConverter.ToUInt32(_cursorBack);

    #endregion

    #region Registros extendidos (los llama la VgaDevice)

    bool CrtcUnlocked1 => Crtc[0x38] == 0x48;
    bool CrtcUnlocked2 => Crtc[0x39] is 0xA5 or 0xA0;

    internal byte ReadCrtc(int index)
    {
        switch (index)
        {
            case 0x2D: return 0x88;       // identificador del chip: 8811h (Trio64)
            case 0x2E: return 0x11;
            case 0x2F: return 0x00;       // revisión
            case 0x30: return 0xE1;       // 86C764
            case 0x36: return 0x9A;       // 2 MB de memoria
            case 0x37: return 0x2B;
            case 0x45:
                _foreIndex = _backIndex = 0; // leer CR45 reinicia las pilas de colores del cursor
                return Crtc[0x45];
            case 0x6B: case 0x6C: // dirección del búfer lineal (alias de CR59/CR5A en el Trio64)
                return Crtc[index == 0x6B ? 0x59 : 0x5A];
            default: return Crtc[index];
        }
    }

    internal void WriteCrtc(int index, byte value)
    {
        if (index is >= 0x2D and <= 0x30 or 0x36 or 0x37) return; // solo lectura
        if (index is >= 0x31 and <= 0x3F and not (0x38 or 0x39) && !CrtcUnlocked1) return;
        if (index >= 0x40 && !CrtcUnlocked2) return;
        Crtc[index] = value;
        switch (index)
        {
            case 0x31:
                _startHigh = _startHigh & ~0x03 | (value >> 4) & 3;
                break;
            case 0x35:
                SetBank(_bank & 0x70 | value & 0x0F);
                break;
            case 0x4A: _cursorFore[_foreIndex++ & 3] = value; break;
            case 0x4B: _cursorBack[_backIndex++ & 3] = value; break;
            case 0x51:
                _startHigh = _startHigh & ~0x0C | (value & 3) << 2;
                SetBank(_bank & 0x4F | (value & 0x0C) << 2);
                break;
            case 0x58: case 0x59: case 0x5A:
                UpdateLinearWindow();
                break;
            case 0x69:
                _startHigh = value & 0x1F;
                break;
            case 0x6A:
                SetBank(value & 0x7F);
                break;
        }
    }

    bool SequencerUnlocked => Sequencer[0x08] == 0x06;

    internal byte ReadSequencer(int index) => index switch
    {
        0x08 => Sequencer[0x08],
        _ when SequencerUnlocked => Sequencer[index],
        _ => 0,
    };

    internal void WriteSequencer(int index, byte value)
    {
        if (index == 0x08 || SequencerUnlocked) Sequencer[index] = value;
        if (index == 0x15) Sequencer[0x15] &= 0xDF; // los bits de "cargar PLL" se borran solos
    }

    /// <summary>Cambio de banco del BIOS (VBE 4F05h): lo deja en CR6A y en CR35/CR51, como la BIOS S3.</summary>
    public void SelectBank(int bank)
    {
        Crtc[0x6A] = (byte)(bank & 0x7F);
        Crtc[0x35] = (byte)(Crtc[0x35] & 0xF0 | bank & 0x0F);
        Crtc[0x51] = (byte)(Crtc[0x51] & ~0x0C | (bank >> 2) & 0x0C);
        SetBank(bank & 0x7F);
    }

    void SetBank(int bank)
    {
        _bank = bank;
        _vga.SvgaBank = bank;
    }

    #endregion

    #region Búfer lineal y E/S mapeada en memoria

    /// <summary>E/S mapeada en memoria (CR53 bit 4): A0000h-A7FFFh es PIX_TRANS y A8000h-AFFFFh, los registros.</summary>
    public bool MemoryMappedIo => (Crtc[0x53] & 0x10) != 0;

    /// <summary>Dirección del búfer lineal activo (0 si no lo hay).</summary>
    public uint LinearAddress => _linearSize == 0 ? 0 : _linearBase;

    void UpdateLinearWindow()
    {
        if (_linearSize != 0) _memory.Map(_linearBase, _linearSize, null);
        _linearSize = 0;
        if ((Crtc[0x58] & 0x10) == 0) return;
        uint size = (Crtc[0x58] & 3) switch { 0 => 0x10000u, 1 => 0x100000u, 2 => 0x200000u, _ => 0x400000u };
        uint address = (uint)(Crtc[0x59] << 24 | Crtc[0x5A] << 16) & ~(size - 1);
        // Solo por encima de la RAM y de los 16 MB del bus ISA, y dentro del bus de direcciones de la CPU
        if (address < 0x1000000 || address < (uint)_memory.RamSize || (ulong)address + size - 1 > _memory.BusMask) return;
        _linearBase = address;
        _linearSize = size;
        _memory.Map(address, size, _window);
    }

    internal byte MmioRead(uint offset) => offset < 0x8000 ? (byte)0xFF : In8((ushort)offset);

    internal void MmioWrite(uint offset, byte value)
    {
        if (offset < 0x8000) PixelTransferByte(value);
        else Out8((ushort)offset, value);
    }

    sealed class LinearWindow(VgaDevice vga) : IMemoryDevice
    {
        public byte Read(uint address) => vga.SvgaMemory[address & (VgaDevice.SvgaMemorySize - 1)];

        public void Write(uint address, byte value)
        {
            vga.CpuWrites++;
            vga.SvgaMemory[address & (VgaDevice.SvgaMemorySize - 1)] = value;
        }
    }

    #endregion
}
