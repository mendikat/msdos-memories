using Emu.Core;
using Emu.Core.Bus;

namespace Emu.Hardware;

/// <summary>Organización de los píxeles en las tarjetas anteriores a la EGA.</summary>
public enum ClassicFormat
{
    Text,
    /// <summary>Dos bits por píxel (CGA, 320×200).</summary>
    FourColors,
    /// <summary>Un bit por píxel (CGA, 640×200).</summary>
    TwoColors,
    /// <summary>Cuatro bits por píxel: dos píxeles por byte (Tandy, 160×200 y 320×200).</summary>
    SixteenColors,
    /// <summary>Cuatro colores en parejas de bytes, uno por bit de color (Tandy, 640×200).</summary>
    FourColorsPaired,
    /// <summary>Hercules: 720×348, un bit por píxel.</summary>
    Hercules,
}

/// <summary>
/// Registros de las tarjetas con el 6845: CGA, Tandy 1000 (la CGA ampliada de la PCjr, con 16 colores y paleta) y
/// Hercules. La imagen se deduce de ellos, como en la tarjeta real, así que también valen los programas que cambian de
/// modo o de paleta sin pasar por la BIOS. La fuente de texto, el cursor y la dirección de inicio se comparten con
/// <see cref="VgaDevice"/>, que es donde los escribe la BIOS.
/// </summary>
public sealed class ClassicVideo : IIoDevice, IMemoryDevice
{
    const int TandyPage = 0x4000;

    readonly Func<double> _nowMs;
    readonly MemoryBus _memory;
    readonly VgaDevice _vga;
    readonly byte[] _timing = new byte[10]; // registros 0-9 del 6845
    readonly byte[]? _tandyMemory;
    int _crtcIndex, _arrayIndex;
    byte _tandyMode, _paletteMask = 0x0F, _pageRegister = 0x3F;

    public ClassicVideo(VideoAdapter adapter, VgaDevice vga, MemoryBus memory, Func<double> nowMs)
    {
        Adapter = adapter;
        _vga = vga;
        _memory = memory;
        _nowMs = nowMs;
        // Una Tandy 1000 con 768 KB: 640 para DOS y 128 de vídeo en ocho páginas de 16 KB
        if (adapter == VideoAdapter.Tandy) _tandyMemory = new byte[8 * TandyPage];
        ResetPalette();
    }

    public static bool IsClassic(VideoAdapter adapter) => adapter is VideoAdapter.Cga or VideoAdapter.Tandy or VideoAdapter.Hercules;

    public VideoAdapter Adapter { get; }
    bool IsHercules => Adapter == VideoAdapter.Hercules;
    bool IsTandy => Adapter == VideoAdapter.Tandy;

    /// <summary>3D8h (3B8h en la Hercules): texto de 80 columnas, gráficos, imagen, 640 puntos y parpadeo.</summary>
    public byte ModeControl { get; private set; } = 0x29;

    /// <summary>3D9h: color de fondo o de primer plano (bits 0-3), intensidad (4) y paleta (5).</summary>
    public byte ColorSelect { get; set; } = 0x30;

    /// <summary>3BFh: bit 0, permite los gráficos; bit 1, la segunda página.</summary>
    public byte HerculesConfig { get; private set; }

    /// <summary>Paleta de la Tandy: el color RGBI de cada uno de los 16.</summary>
    public byte[] Palette { get; } = new byte[16];

    public byte Border { get; set; }

    void ResetPalette()
    {
        for (int i = 0; i < 16; i++) Palette[i] = (byte)i;
    }

    public void RegisterPorts(IoBus io)
    {
        if (IsHercules)
        {
            io.Register(0x3B0, 12, this); // 3BCh-3BEh es el puerto de impresora de las tarjetas monocromas: no lo hay
            io.Register(0x3BF, 1, this);
            return;
        }
        io.Register(0x3D0, 16, this);
    }

    public void Map(MemoryBus memory)
    {
        if (IsTandy) memory.Map(0xB8000, 0x8000, this);
        memory.Map(0xA0000, 0x10000, OpenBus.Instance);
    }

    /// <summary>Deja los registros como la BIOS en un modo de vídeo.</summary>
    public void SetMode(int mode)
    {
        ReadOnlySpan<byte> timing = mode switch
        {
            7 => [0x61, 0x50, 0x52, 0x0F, 0x19, 0x06, 0x19, 0x19, 0x02, 0x0D],
            <= 1 => [0x38, 0x28, 0x2D, 0x0A, 0x1F, 0x06, 0x19, 0x1C, 0x02, 0x07],
            <= 3 => [0x71, 0x50, 0x5A, 0x0A, 0x1F, 0x06, 0x19, 0x1C, 0x02, 0x07],
            9 or 10 => [0x71, 0x50, 0x5A, 0x0A, 0x3F, 0x06, 0x32, 0x38, 0x02, 0x03],
            _ => [0x38, 0x28, 0x2D, 0x0A, 0x7F, 0x06, 0x64, 0x70, 0x02, 0x01],
        };
        timing.CopyTo(_timing);
        ModeControl = mode switch
        {
            0 => 0x2C, 1 => 0x28, 2 => 0x2D, 4 => 0x2A, 5 => 0x2E, 6 => 0x1E, 8 => 0x2A, 9 => 0x2B, 10 => 0x3B, _ => 0x29,
        };
        ColorSelect = (byte)(mode == 6 ? 0x3F : 0x30);
        HerculesConfig = 0;
        Border = 0;
        ResetPalette();
        _paletteMask = 0x0F;
        _tandyMode = (byte)(mode switch { 8 or 9 => 0x10, 10 => 0x08, _ => 0 });
        _pageRegister = (byte)(mode >= 9 ? 0xF6 : 0x3F);
    }

    #region Imagen

    public bool IsGraphics => Format != ClassicFormat.Text;

    public ClassicFormat Format
    {
        get
        {
            if ((ModeControl & 0x02) == 0) return ClassicFormat.Text;
            if (IsHercules) return (HerculesConfig & 1) != 0 ? ClassicFormat.Hercules : ClassicFormat.Text;
            if (IsTandy && (_tandyMode & 0x10) != 0) return ClassicFormat.SixteenColors;
            if (IsTandy && (_tandyMode & 0x08) != 0) return ClassicFormat.FourColorsPaired;
            return (ModeControl & 0x10) != 0 ? ClassicFormat.TwoColors : ClassicFormat.FourColors;
        }
    }

    /// <summary>Filas de caracteres (en gráficos, grupos de líneas) que se ven, y líneas de cada una.</summary>
    public int Rows => Math.Clamp(_timing[6] & 0x7F, 1, 127);
    public int LinesPerRow => (_timing[9] & 0x1F) + 1;

    /// <summary>Caracteres por fila: cada uno son dos bytes de memoria.</summary>
    public int Columns => Math.Clamp((int)_timing[1], 1, 132);

    public int StartAddress => (_vga.Crtc[0x0C] << 8 | _vga.Crtc[0x0D]) * 2;

    public bool Blink => (ModeControl & 0x20) != 0;

    /// <summary>Bancos de 8 KB por los que se reparten las líneas en los modos gráficos.</summary>
    int Banks => IsHercules ? 4 : IsTandy && (_pageRegister & 0x80) != 0 ? 4 : 2;

    /// <summary>Byte de memoria de texto que se está mostrando.</summary>
    public byte TextByte(int offset) =>
        IsTandy ? _tandyMemory![(_pageRegister & 7) * TandyPage + (offset & (TandyPage - 1))]
        : IsHercules ? _memory.Ram[0xB0000 + (offset & 0x7FFF)]
        : _memory.Ram[0xB8000 + (offset & 0x3FFF)];

    /// <summary>Byte <paramref name="x"/> de la línea de pantalla <paramref name="y"/> en los modos gráficos.</summary>
    public byte GraphicsByte(int x, int y)
    {
        int lines = LinesPerRow, bank = y % lines & (Banks - 1);
        int offset = bank * 0x2000 + ((StartAddress + y / lines * Columns * 2 + x) & 0x1FFF);
        if (IsTandy)
        {
            int page = Banks == 4 ? _pageRegister & 6 : _pageRegister & 7;
            return _tandyMemory![(page * TandyPage + offset) & (_tandyMemory.Length - 1)];
        }
        if (IsHercules) return _memory.Ram[((ModeControl & 0x80) != 0 ? 0xB8000 : 0xB0000) + offset];
        return _memory.Ram[0xB8000 + offset];
    }

    /// <summary>Color RGBI (0-15) de un color de la memoria: pasa por la paleta en la Tandy.</summary>
    public int ColorOf(int color) => IsTandy ? Palette[color & _paletteMask] : color;

    /// <summary>Color RGBI de un valor de píxel en los modos de 4 y de 2 colores, según 3D8h y 3D9h.</summary>
    public int CgaColor(int pixel)
    {
        if (Format == ClassicFormat.TwoColors) return ColorOf(pixel == 0 ? 0 : ColorSelect & 0x0F);
        if (pixel == 0) return ColorOf(ColorSelect & 0x0F);
        int intensity = (ColorSelect & 0x10) != 0 ? 8 : 0;
        // Sin color (bit 2 de 3D8h), un monitor RGB muestra la tercera paleta: cian, rojo y blanco
        int color = (ModeControl & 0x04) != 0 ? pixel switch { 1 => 3, 2 => 4, _ => 7 }
            : (ColorSelect & 0x20) != 0 ? pixel * 2 + 1 : pixel * 2;
        return ColorOf(color | intensity);
    }

    #endregion

    #region Páginas de la Tandy

    /// <summary>3DFh: página que se ve (bits 0-2), la que ve la CPU en B8000h (3-5) y el reparto en bancos (6-7).</summary>
    public byte PageRegister
    {
        get => _pageRegister;
        set => _pageRegister = value;
    }

    int TandyAddress(uint address)
    {
        // La ventana es de 32 KB: en una página par se ven ella y la siguiente; en una impar, la misma dos veces
        int offset = (int)(address - 0xB8000), page = _pageRegister >> 3 & 7 | offset >> 14;
        return page * TandyPage + (offset & (TandyPage - 1));
    }

    byte IMemoryDevice.Read(uint address) => _tandyMemory![TandyAddress(address)];

    void IMemoryDevice.Write(uint address, byte value)
    {
        _vga.CpuWrites++;
        _tandyMemory![TandyAddress(address)] = value;
    }

    #endregion

    #region Puertos

    /// <summary>3DAh: bit 0, se puede escribir sin nieve; bit 3, retrazo vertical (60 Hz, 262 líneas).</summary>
    byte ColorStatus()
    {
        const double frameMs = 1000.0 / 59.92, lineMs = frameMs / 262;
        double t = _nowMs() % frameMs;
        bool blank = t >= lineMs * 200 || t % lineMs >= lineMs * 0.7;
        return (byte)((blank ? 0x01 : 0) | (t >= lineMs * 224 && t < lineMs * 240 ? 0x08 : 0) | 0x06);
    }

    /// <summary>3BAh: bit 0, retrazo horizontal; bit 3, punto encendido; bit 7, a cero en el vertical (lo propio de la Hercules).</summary>
    byte MonoStatus()
    {
        const double frameMs = 20, lineMs = frameMs / 370;
        double t = _nowMs() % frameMs, inLine = t % lineMs;
        return (byte)((inLine >= lineMs * 0.8 ? 0x01 : 0) | (inLine < lineMs * 0.4 ? 0x08 : 0) | (t >= lineMs * 350 && t < lineMs * 366 ? 0 : 0x80));
    }

    public byte In8(ushort port)
    {
        int low = port & 0x0F;
        if (low < 8)
            return (low & 1) != 0 && _crtcIndex is >= 0x0E and <= 0x11 ? _vga.Crtc[_crtcIndex] : (byte)0xFF;
        return low switch
        {
            0x0A => IsHercules ? MonoStatus() : ColorStatus(),
            _ => 0xFF,
        };
    }

    public void Out8(ushort port, byte value)
    {
        int low = port & 0x0F;
        switch (low)
        {
            case < 8 when (low & 1) == 0:
                _crtcIndex = value & 0x1F;
                break;
            case < 8:
                if (_crtcIndex < 10) _timing[_crtcIndex] = value;
                else if (_crtcIndex < 16) _vga.Crtc[_crtcIndex] = value;
                break;
            case 0x08:
                ModeControl = value;
                break;
            case 0x09:
                ColorSelect = value;
                break;
            case 0x0A when IsTandy:
                _arrayIndex = value & 0x1F;
                break;
            case 0x0E when IsTandy:
                switch (_arrayIndex)
                {
                    case 0x01: _paletteMask = (byte)(value & 0x0F); break;
                    case 0x02: Border = (byte)(value & 0x0F); break;
                    case 0x03: _tandyMode = value; break;
                    case >= 0x10: Palette[_arrayIndex & 0x0F] = (byte)(value & 0x0F); break;
                }
                break;
            case 0x0F when IsTandy:
                _pageRegister = value;
                break;
            case 0x0F when IsHercules:
                HerculesConfig = value;
                break;
        }
    }

    #endregion
}
