namespace Emu.Machine.Bios;

/// <summary>INT 10h en modo gráfico: píxeles, caracteres dibujados, desplazamiento y paleta CGA.</summary>
public sealed partial class PcBios
{
    VideoKind CurrentKind => VgaModes.Get(VideoMode, Adapter)?.Kind ?? VideoKind.Text;

    int GraphicsWidth => VgaModes.Get(VideoMode, Adapter)?.Width ?? 640;
    int GraphicsHeight => VgaModes.Get(VideoMode, Adapter)?.Height ?? 200;

    /// <summary>INT 10h AH=0Ch. Con el bit 7 del color, el píxel se combina con XOR.</summary>
    void PutPixel(int x, int y, byte color)
    {
        if (x < 0 || y < 0 || x >= GraphicsWidth || y >= GraphicsHeight) return;
        bool xor = (color & 0x80) != 0 && CurrentKind != VideoKind.Linear256;
        var planes = _m.Vga.Planes;

        void Combine(uint addr, int mask, int value)
        {
            byte old = Mem.Read8(addr);
            Mem.Write8(addr, (byte)(xor ? old ^ value : old & ~mask | value));
        }

        switch (CurrentKind)
        {
            case VideoKind.Cga4:
            {
                uint addr = CgaAddress(x / 4, y);
                int shift = (3 - (x & 3)) * 2;
                byte old = Mem.Read8(addr), value = (byte)((color & 3) << shift);
                Mem.Write8(addr, xor ? (byte)(old ^ value) : (byte)((old & ~(3 << shift)) | value));
                break;
            }
            case VideoKind.Cga2:
            {
                uint addr = CgaAddress(x / 8, y);
                int bit = 0x80 >> (x & 7);
                byte old = Mem.Read8(addr);
                byte value = (color & 1) != 0 ? (byte)bit : (byte)0;
                Mem.Write8(addr, xor ? (byte)(old ^ value) : (byte)((old & ~bit) | value));
                break;
            }
            case VideoKind.Tandy16:
            {
                int shift = (x & 1) != 0 ? 0 : 4;
                Combine(TandyAddress(x / 2, y), 0x0F << shift, (color & 0x0F) << shift);
                break;
            }
            case VideoKind.Tandy4: // parejas de bytes: el primero lleva el bit 0 del color y el segundo el 1
            {
                int bit = 0x80 >> (x & 7);
                uint addr = TandyAddress(x / 8 * 2, y);
                Combine(addr, bit, (color & 1) != 0 ? bit : 0);
                Combine(addr + 1, bit, (color & 2) != 0 ? bit : 0);
                break;
            }
            case VideoKind.Planar16:
            {
                int offset = y * (GraphicsWidth / 8) + x / 8;
                int bit = 0x80 >> (x & 7);
                for (int p = 0; p < 4; p++)
                {
                    bool on = (color & (1 << p)) != 0;
                    if (xor) { if (on) planes[p][offset] ^= (byte)bit; }
                    else planes[p][offset] = on ? (byte)(planes[p][offset] | bit) : (byte)(planes[p][offset] & ~bit);
                }
                break;
            }
            case VideoKind.Linear256:
            {
                int linear = y * GraphicsWidth + x;
                planes[linear & 3][linear >> 2] = color;
                break;
            }
        }
    }

    /// <summary>INT 10h AH=0Dh.</summary>
    byte GetPixel(int x, int y)
    {
        if (x < 0 || y < 0 || x >= GraphicsWidth || y >= GraphicsHeight) return 0;
        var planes = _m.Vga.Planes;
        switch (CurrentKind)
        {
            case VideoKind.Cga4:
                return (byte)((Mem.Read8(CgaAddress(x / 4, y)) >> ((3 - (x & 3)) * 2)) & 3);
            case VideoKind.Cga2:
                return (byte)((Mem.Read8(CgaAddress(x / 8, y)) >> (7 - (x & 7))) & 1);
            case VideoKind.Tandy16:
                return (byte)(Mem.Read8(TandyAddress(x / 2, y)) >> ((x & 1) != 0 ? 0 : 4) & 0x0F);
            case VideoKind.Tandy4:
            {
                uint addr = TandyAddress(x / 8 * 2, y);
                int shift = 7 - (x & 7);
                return (byte)(Mem.Read8(addr) >> shift & 1 | (Mem.Read8(addr + 1) >> shift & 1) << 1);
            }
            case VideoKind.Planar16:
            {
                int offset = y * (GraphicsWidth / 8) + x / 8, shift = 7 - (x & 7), color = 0;
                for (int p = 0; p < 4; p++) color |= ((planes[p][offset] >> shift) & 1) << p;
                return (byte)color;
            }
            case VideoKind.Linear256:
            {
                int linear = y * GraphicsWidth + x;
                return planes[linear & 3][linear >> 2];
            }
            default:
                return 0;
        }
    }

    /// <summary>Modos CGA: las líneas pares en B8000h y las impares en BA000h, 80 bytes por línea.</summary>
    static uint CgaAddress(int byteX, int y) => 0xB8000u + (uint)((y & 1) * 0x2000 + (y >> 1) * 80 + byteX);

    /// <summary>Modos de la Tandy: el 8 como los de CGA; el 9 y el 0Ah, 160 bytes por línea en cuatro bancos de 8 KB.</summary>
    uint TandyAddress(int byteX, int y) =>
        VideoMode == 8 ? CgaAddress(byteX, y) : 0xB8000u + (uint)((y & 3) * 0x2000 + (y >> 2) * 160 + byteX);

    /// <summary>Dibuja un carácter de la ROM en una celda (fondo 0; con el bit 7 del color, XOR sin fondo).</summary>
    void DrawChar(int row, int col, byte ch, byte color)
    {
        int h = CharHeight;
        var font = h switch { 14 => _fonts.Font8x14, 16 => _fonts.Font8x16, _ => _fonts.Font8x8 };
        if (h is not (8 or 14 or 16)) h = 8;
        bool xor = (color & 0x80) != 0 && CurrentKind != VideoKind.Linear256;
        int x0 = col * 8, y0 = row * h;
        for (int y = 0; y < h; y++)
        {
            byte bits = font[ch * h + y];
            for (int x = 0; x < 8; x++)
            {
                bool on = (bits & (0x80 >> x)) != 0;
                if (on) PutPixel(x0 + x, y0 + y, color);
                else if (!xor) PutPixel(x0 + x, y0 + y, 0);
            }
        }
    }

    /// <summary>Desplazamiento de una ventana de celdas en modo gráfico (rellena con el color indicado).</summary>
    void ScrollGraphics(bool up, int lines, byte fill, int top, int left, int bottom, int right)
    {
        int h = CharHeight;
        int x0 = left * 8, x1 = (right + 1) * 8;
        int y0 = top * h, y1 = (bottom + 1) * h, shift = lines * h;
        if (fill >= 0x80 && CurrentKind != VideoKind.Linear256) fill &= 0x7F;
        if (CurrentKind == VideoKind.Linear256) fill = 0;

        for (int i = 0; i < y1 - y0; i++)
        {
            int y = up ? y0 + i : y1 - 1 - i;
            int source = up ? y + shift : y - shift;
            bool copy = up ? source < y1 : source >= y0;
            for (int x = x0; x < x1; x++) PutPixel(x, y, copy ? GetPixel(x, source) : fill);
        }
    }

    /// <summary>
    /// INT 10h AH=0Bh (paleta CGA). BH=0: color de fondo/borde en BL (bit 4 = intensidad de la paleta);
    /// BH=1: paleta 0 (verde/rojo/marrón) o 1 (cian/magenta/blanco) en los modos de 4 colores.
    /// </summary>
    void SetCgaPalette(byte bh, byte bl)
    {
        var vga = _m.Vga;
        byte reg = Bda8(0x66);
        if (bh == 0) reg = (byte)((reg & 0x20) | (bl & 0x1F));
        else reg = (byte)((reg & 0x1F) | ((bl & 1) << 5));
        SetBda8(0x66, reg);
        if (_m.Classic is { } classic)
        {
            classic.ColorSelect = reg;
            // En los modos de la Tandy no actúa ese registro: el fondo y las paletas de 4 colores van en los de paleta
            if (CurrentKind is VideoKind.Tandy16 or VideoKind.Tandy4 && bh == 0) classic.Palette[0] = (byte)(bl & 0x0F);
            if (CurrentKind == VideoKind.Tandy4 && bh != 0)
                for (int i = 1; i < 4; i++) classic.Palette[i] = (byte)(i * 2 + (bl & 1));
            return;
        }

        static byte ToAttr(int c) => (byte)((c & 7) | ((c & 8) << 1));
        byte background = ToAttr(reg & 0x0F);
        if (CurrentKind == VideoKind.Cga4)
        {
            byte intensity = (byte)((reg & 0x10) != 0 ? 0x10 : 0);
            byte[] colors = (reg & 0x20) != 0 ? [3, 5, 7] : [2, 4, 6];
            vga.Attribute[0] = background;
            for (int i = 0; i < 3; i++) vga.Attribute[i + 1] = (byte)(colors[i] | intensity);
        }
        else if (CurrentKind == VideoKind.Cga2)
        {
            vga.Attribute[1] = ToAttr(reg & 0x0F); // en 640×200 BL fija el color de primer plano
            vga.MarkDirty();
            return;
        }
        vga.Attribute[0x11] = background; // borde
        vga.MarkDirty();
    }
}
