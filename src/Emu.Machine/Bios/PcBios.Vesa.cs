using Emu.Hardware;

namespace Emu.Machine.Bios;

/// <summary>
/// BIOS VESA. Con la SVGA genérica, VBE 1.2: modos de 256 colores con ventana de 64 KB en A0000h y cambio de banco
/// (INT 10h AX=4F05h o la función de ventana por llamada lejana), lo que usaban los juegos de la época (DIV Games
/// Studio, etc.). Con la S3 Trio64, VBE 2.0: además modos de 15, 16 y 32 bits por píxel y búfer lineal (bit 14 del
/// modo), y los registros S3 programados como los deja su BIOS, que es lo que esperan sus controladores.
/// En ambos casos, 2 MB de memoria de vídeo.
/// </summary>
public sealed partial class PcBios
{
    public const ushort VbeSuccess = 0x004F, VbeFailed = 0x014F;

    /// <summary>Modos VESA estándar de 256 colores (números de la especificación).</summary>
    public static readonly SvgaMode[] VesaModes =
    [
        new(0x100, 640, 400, 640),
        new(0x101, 640, 480, 640),
        new(0x103, 800, 600, 800),
        new(0x105, 1024, 768, 1024),
    ];

    /// <summary>Modos de la S3 Trio64 con 2 MB: los de 256 colores y los de color directo que caben en la memoria.</summary>
    public static readonly SvgaMode[] S3Modes =
    [
        .. VesaModes,
        new(0x107, 1280, 1024, 1280),
        new(0x110, 640, 480, 1280, 15),
        new(0x111, 640, 480, 1280, 16),
        new(0x112, 640, 480, 2560, 32),
        new(0x113, 800, 600, 1600, 15),
        new(0x114, 800, 600, 1600, 16),
        new(0x115, 800, 600, 3200, 32),
        new(0x116, 1024, 768, 2048, 15),
        new(0x117, 1024, 768, 2048, 16),
        // Números propios de la BIOS S3 para los mismos modos de 256 colores
        new(0x201, 640, 480, 640),
        new(0x203, 800, 600, 800),
        new(0x205, 1024, 768, 1024),
        new(0x207, 1280, 1024, 1280),
    ];

    IReadOnlyList<SvgaMode> SvgaModes => _m.S3 != null ? S3Modes : VesaModes;

    const int VesaMemoryBlocks = VgaDevice.SvgaMemorySize / 0x10000;

    ushort _vesaModeList, _vesaOem, _vesaVendor, _vesaProduct, _vesaRevision, _vesaWindowFunction;

    static readonly bool TraceVesa = Environment.GetEnvironmentVariable("EMU_TRACE_VESA") == "1";

    void BuildVesa()
    {
        var list = new List<byte>();
        foreach (var m in SvgaModes) list.AddRange([(byte)m.Number, (byte)(m.Number >> 8)]);
        list.AddRange([0xFF, 0xFF]);
        _vesaModeList = Emit([.. list]);
        _vesaOem = Emit(_m.S3 != null ? [.. "S3 Incorporated. Trio64"u8, 0] : [.. System.Text.Encoding.ASCII.GetBytes(Emu.Core.AppInfo.Name + " SVGA"), 0]);
        _vesaVendor = Emit([.. "S3 Incorporated."u8, 0]);
        _vesaProduct = Emit([.. "Trio64"u8, 0]);
        _vesaRevision = Emit([.. "Rev 00"u8, 0]);
        // Función de ventana (WinFuncPtr): BH=0 fija, BH=1 consulta; BL=ventana, DX=posición. Vuelve con RETF.
        _vesaWindowFunction = Emit([.. Trap(Register(VesaWindowFunction)), 0xCB]);
    }

    void VesaWindowFunction() => VesaWindow();

    void Vesa()
    {
        if (TraceVesa) Console.Error.WriteLine($"[VBE] AX={Cpu.AX:X4} BX={Cpu.BX:X4} CX={Cpu.CX:X4} DX={Cpu.DX:X4} ES:DI={Cpu.ES:X4}:{Cpu.DI:X4}");
        var vga = _m.Vga;
        uint buffer = Linear(Cpu.ES, Cpu.DI);
        switch (Cpu.AL)
        {
            case 0x00: WriteVbeInfo(buffer); break;
            case 0x01:
                if (SvgaModes.FirstOrDefault(m => m.Number == (Cpu.CX & 0x3FF)) is not { } info) { Cpu.AX = VbeFailed; return; }
                WriteModeInfo(buffer, info);
                break;
            case 0x02:
                if (!SetVesaMode(Cpu.BX)) { Cpu.AX = VbeFailed; return; }
                break;
            case 0x03:
                Cpu.BX = (ushort)(vga.Svga?.Number ?? VideoMode);
                if (vga.Svga != null && _m.S3?.LinearAddress is > 0) Cpu.BX |= 0x4000;
                break;
            case 0x05:
                if (!VesaWindow()) { Cpu.AX = VbeFailed; return; }
                break;
            case 0x06:
                if (!ScanLineLength()) { Cpu.AX = VbeFailed; return; }
                break;
            case 0x07:
                if (vga.Svga is not { } mode) { Cpu.AX = VbeFailed; return; }
                if ((Cpu.BL & 0x7F) == 0)
                {
                    SetDisplayStart(Cpu.DX * mode.BytesPerLine + Cpu.CX * mode.BytesPerPixel);
                }
                else if (Cpu.BL == 1)
                {
                    Cpu.BH = 0;
                    Cpu.CX = (ushort)(vga.SvgaDisplayStart % mode.BytesPerLine / mode.BytesPerPixel);
                    Cpu.DX = (ushort)(vga.SvgaDisplayStart / mode.BytesPerLine);
                }
                else { Cpu.AX = VbeFailed; return; }
                break;
            case 0x08: // anchura del DAC: solo 6 bits, como una VGA
                if (Cpu.BL > 1) { Cpu.AX = VbeFailed; return; }
                Cpu.BH = 6;
                break;
            case 0x09: // paleta: entradas de 4 bytes (azul, verde, rojo, relleno)
            {
                int first = Cpu.DX, count = Cpu.CX;
                if (first + count > 256 || (Cpu.BL & 0x7F) > 1) { Cpu.AX = VbeFailed; return; }
                for (int i = 0; i < count; i++)
                {
                    uint e = buffer + (uint)(i * 4);
                    int d = (first + i) * 3;
                    if ((Cpu.BL & 0x7F) == 0)
                    {
                        vga.Dac[d] = (byte)(Mem.Read8(e + 2) & 0x3F);
                        vga.Dac[d + 1] = (byte)(Mem.Read8(e + 1) & 0x3F);
                        vga.Dac[d + 2] = (byte)(Mem.Read8(e) & 0x3F);
                    }
                    else
                    {
                        Mem.Write8(e, vga.Dac[d + 2]);
                        Mem.Write8(e + 1, vga.Dac[d + 1]);
                        Mem.Write8(e + 2, vga.Dac[d]);
                        Mem.Write8(e + 3, 0);
                    }
                }
                vga.MarkDirty();
                break;
            }
            default: // 04h (guardar estado), 0Ah (interfaz de modo protegido) y otras: no disponibles
                Cpu.AX = VbeFailed;
                return;
        }
        Cpu.AX = VbeSuccess;
    }

    void WriteVbeInfo(uint addr)
    {
        // Un programa de VBE 2.0 pone "VBE2" en el búfer y reserva 512 bytes
        bool vbe2 = _m.S3 != null && Mem.Read8(addr) == 'V' && Mem.Read8(addr + 1) == 'B' && Mem.Read8(addr + 2) == 'E' && Mem.Read8(addr + 3) == '2';
        uint size = vbe2 ? 512u : 256u;
        for (uint i = 0; i < size; i++) Mem.Write8(addr + i, 0);
        for (int i = 0; i < 4; i++) Mem.Write8(addr + (uint)i, (byte)"VESA"[i]);
        Mem.Write16(addr + 4, (ushort)(_m.S3 != null ? 0x0200 : 0x0102));
        Mem.Write16(addr + 6, _vesaOem);
        Mem.Write16(addr + 8, RomSeg);
        // 10-13: capacidades a cero (DAC fijo de 6 bits)
        Mem.Write16(addr + 14, _vesaModeList);
        Mem.Write16(addr + 16, RomSeg);
        Mem.Write16(addr + 18, VesaMemoryBlocks);        // memoria en bloques de 64 KB
        if (!vbe2) return;
        Mem.Write16(addr + 20, 0x0100);                  // revisión del software
        Mem.Write16(addr + 22, _vesaVendor);
        Mem.Write16(addr + 24, RomSeg);
        Mem.Write16(addr + 26, _vesaProduct);
        Mem.Write16(addr + 28, RomSeg);
        Mem.Write16(addr + 30, _vesaRevision);
        Mem.Write16(addr + 32, RomSeg);
    }

    void WriteModeInfo(uint addr, SvgaMode mode)
    {
        bool s3 = _m.S3 != null;
        for (uint i = 0; i < 256; i++) Mem.Write8(addr + i, 0);
        Mem.Write16(addr + 0, (ushort)(s3 ? 0x009B : 0x001B)); // admitido, info extendida, color, gráfico (y búfer lineal)
        Mem.Write8(addr + 2, 0x07);                      // ventana A: existe, se lee y se escribe
        Mem.Write8(addr + 3, 0x00);                      // sin ventana B
        Mem.Write16(addr + 4, 64);                       // granularidad (KB)
        Mem.Write16(addr + 6, 64);                       // tamaño (KB)
        Mem.Write16(addr + 8, 0xA000);
        Mem.Write16(addr + 10, 0);
        Mem.Write16(addr + 12, _vesaWindowFunction);
        Mem.Write16(addr + 14, RomSeg);
        Mem.Write16(addr + 16, (ushort)mode.BytesPerLine);
        Mem.Write16(addr + 18, (ushort)mode.Width);
        Mem.Write16(addr + 20, (ushort)mode.Height);
        Mem.Write8(addr + 22, 8);                        // celda de carácter
        Mem.Write8(addr + 23, 16);
        Mem.Write8(addr + 24, 1);                        // planos
        Mem.Write8(addr + 25, (byte)mode.BitsPerPixel);
        Mem.Write8(addr + 26, 1);                        // bancos
        Mem.Write8(addr + 27, (byte)(mode.BitsPerPixel == 8 ? 4 : 6)); // empaquetado o color directo
        Mem.Write8(addr + 28, 0);
        Mem.Write8(addr + 29, (byte)Math.Max(0, VgaDevice.SvgaMemorySize / (mode.BytesPerLine * mode.Height) - 1)); // páginas extra
        Mem.Write8(addr + 30, 1);
        // Color directo: tamaño y posición de rojo, verde, azul y reservado
        byte[] masks = mode.BitsPerPixel switch
        {
            15 => [5, 10, 5, 5, 5, 0, 1, 15],
            16 => [5, 11, 6, 5, 5, 0, 0, 0],
            32 => [8, 16, 8, 8, 8, 0, 8, 24],
            _ => [],
        };
        for (int i = 0; i < masks.Length; i++) Mem.Write8(addr + 31 + (uint)i, masks[i]);
        if (s3) Mem.Write32(addr + 40, S3Trio64.DefaultLinearAddress); // VBE 2.0: dirección del búfer lineal
    }

    bool SetVesaMode(ushort bx)
    {
        int number = bx & 0x3FF; // 100h-1FFh: VESA; 200h-2FFh: modos propios de la S3
        bool clear = (bx & 0x8000) == 0;
        bool linear = (bx & 0x4000) != 0;
        if (number < 0x100)
        {
            SetVideoMode((byte)(number | (clear ? 0 : 0x80)));
            return VgaModes.Get(number, Adapter) != null;
        }
        if (linear && _m.S3 is null) return false; // VBE 1.2: sin búfer lineal
        if (SvgaModes.FirstOrDefault(m => m.Number == number) is not { } mode) return false;

        // Base VGA de 256 colores (registros, DAC por defecto) y encima la SVGA empaquetada
        SetVideoMode(0x13 | 0x80);
        var vga = _m.Vga;
        vga.Svga = mode;
        vga.SvgaBank = 0;
        vga.SvgaDisplayStart = 0;
        _m.S3?.ProgramMode(mode, linear);
        if (clear) Array.Clear(vga.SvgaMemory);
        SetBda16(0x4A, (ushort)(mode.Width / 8));
        SetBda8(0x84, (byte)(mode.Height / 16 - 1));
        SetBda8(0x85, 16);
        MouseModeChanged();
        vga.MarkDirty();
        return true;
    }

    void SetDisplayStart(int bytes)
    {
        _m.Vga.SvgaDisplayStart = bytes;
        _m.S3?.SetDisplayStart(bytes);
    }

    bool VesaWindow()
    {
        var vga = _m.Vga;
        if (Cpu.BL != 0) return false; // solo hay ventana A
        if (Cpu.BH == 0)
        {
            if (Cpu.DX >= VesaMemoryBlocks) return false;
            if (_m.S3 is { } s3) s3.SelectBank(Cpu.DX);
            else vga.SvgaBank = Cpu.DX;
            return true;
        }
        if (Cpu.BH == 1)
        {
            Cpu.DX = (ushort)vga.SvgaBank;
            return true;
        }
        return false;
    }

    bool ScanLineLength()
    {
        var vga = _m.Vga;
        if (vga.Svga is not { } mode) return false;
        int pixel = mode.BytesPerPixel;
        int? bytes = Cpu.BL switch { 0 => Cpu.CX * pixel, 2 => Cpu.CX, 1 => mode.BytesPerLine, 3 => 2048 * pixel, _ => null };
        if (bytes is not int b || b < mode.Width * pixel && Cpu.BL is 0 or 2) return false;
        if (_m.S3 != null) b = (b + 7) & ~7; // la S3 cuenta el ancho de línea en grupos de 8 bytes
        if (Cpu.BL is 0 or 2)
        {
            vga.Svga = mode = mode with { BytesPerLine = b };
            _m.S3?.SetPitch(b);
        }
        Cpu.BX = (ushort)b;
        Cpu.CX = (ushort)(b / pixel);
        Cpu.DX = (ushort)Math.Min(0xFFFF, VgaDevice.SvgaMemorySize / b);
        return true;
    }
}
