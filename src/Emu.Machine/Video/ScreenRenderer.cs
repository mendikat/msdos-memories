using System.Text;
using Emu.Hardware;
using Emu.Machine.Bios;

namespace Emu.Machine.Video;

/// <summary>
/// Convierte el estado de la VGA en píxeles BGRA (0xAARRGGBB). El tipo de imagen y su tamaño se deducen
/// de los registros (no del número de modo del BIOS), así funcionan también los programas que programan
/// la VGA directamente (Mode X, 320×240, desplazamiento por la dirección de inicio...).
/// Se ejecuta en el hilo de la interfaz; lee la memoria de la máquina sin bloquearla.
/// </summary>
public sealed class ScreenRenderer
{
    readonly uint[] _palette16 = new uint[16];
    readonly uint[] _palette256 = new uint[256];

    public int Width { get; private set; }
    public int Height { get; private set; }
    public uint[] Pixels { get; private set; } = [];

    /// <summary>
    /// Colores elegidos por el usuario para el modo texto (0xFFRRGGBB): sustituyen al negro (color 0) y al gris claro
    /// (color 7), los del texto normal de DOS. Los demás colores, y los modos gráficos, no cambian. Null: el original.
    /// </summary>
    public uint? TextBackground { get; set; }
    public uint? TextForeground { get; set; }

    /// <summary>Texto informativo cuando el modo actual no se puede dibujar (no se usa con los modos soportados).</summary>
    public string? Message { get; private set; }

    /// <summary>Dibuja un fotograma. Devuelve true si cambiaron las dimensiones.</summary>
    public bool Render(PcMachine machine, bool blinkOn, bool cursorOn)
    {
        var vga = machine.Vga;
        Message = null;
        BuildPalettes(vga);

        if (machine.Classic is { } classic)
        {
            if (!classic.IsGraphics) return RenderText(machine, blinkOn, cursorOn);
            bool resized = RenderClassic(classic);
            DrawGraphicsMouse(machine.Mouse);
            return resized;
        }

        if (vga.Svga is { } svga)
        {
            bool resized = RenderSvga(vga, svga);
            DrawGraphicsMouse(machine.Mouse);
            return resized;
        }
        if ((vga.Graphics[6] & 1) == 0) return RenderText(machine, blinkOn, cursorOn);

        int memoryMap = (vga.Graphics[6] >> 2) & 3;
        bool changed;
        if ((vga.Graphics[5] & 0x40) != 0) changed = Render256(vga);
        else if (memoryMap == 3) changed = (vga.Graphics[5] & 0x20) != 0 ? RenderCga4(machine) : RenderCga2(machine);
        else changed = RenderPlanar(vga);
        DrawGraphicsMouse(machine.Mouse);
        return changed;
    }

    /// <summary>
    /// Cursor gráfico del ratón: 16×16 con máscara de pantalla (AND) y de cursor (XOR), como lo dibuja MOUSE.COM,
    /// pero sobre la imagen final: la memoria de vídeo no se toca.
    /// </summary>
    void DrawGraphicsMouse(MouseState mouse)
    {
        if (!mouse.Visible) return;
        int px = mouse.X * Width / Math.Max(1, mouse.VirtualWidth) - mouse.HotX;
        int py = mouse.Y * Height / Math.Max(1, mouse.VirtualHeight) - mouse.HotY;
        for (int row = 0; row < 16; row++)
        {
            int y = py + row;
            if (y < 0 || y >= Height) continue;
            ushort screen = mouse.ScreenMask[row], cursor = mouse.CursorMask[row];
            for (int bit = 0; bit < 16; bit++)
            {
                int x = px + bit;
                if (x < 0 || x >= Width) continue;
                bool and = (screen & (0x8000 >> bit)) != 0, xor = (cursor & (0x8000 >> bit)) != 0;
                ref uint p = ref Pixels[y * Width + x];
                p = (and, xor) switch
                {
                    (false, false) => 0xFF000000,
                    (false, true) => 0xFFFFFFFF,
                    (true, true) => p ^ 0x00FFFFFF,
                    _ => p,
                };
            }
        }
    }

    void BuildPalettes(VgaDevice vga)
    {
        for (int i = 0; i < 256; i++)
        {
            int d = (i & vga.PelMask) * 3;
            _palette256[i] = 0xFF000000 | (uint)Expand(vga.Dac[d]) << 16 | (uint)Expand(vga.Dac[d + 1]) << 8 | Expand(vga.Dac[d + 2]);
        }
        for (int i = 0; i < 16; i++) _palette16[i] = _palette256[vga.Attribute[i] & 0x3F];
    }

    static byte Expand(byte six) => (byte)((six << 2) | (six >> 4));

    #region Geometría a partir del CRTC

    /// <summary>Líneas visibles (registro 12h y bits de desbordamiento) divididas por las repeticiones de línea.</summary>
    static int VisibleHeight(VgaDevice vga)
    {
        var c = vga.Crtc;
        int lines = (c[0x12] | ((c[0x07] & 0x02) << 7) | ((c[0x07] & 0x40) << 3)) + 1;
        int repeat = (c[0x09] & 0x1F) + 1;
        if ((c[0x09] & 0x80) != 0) repeat *= 2;
        return Math.Clamp(lines / repeat, 1, 600);
    }

    static int Characters(VgaDevice vga) => Math.Clamp(vga.Crtc[0x01] + 1, 1, 132);

    static int StartAddress(VgaDevice vga) => vga.Crtc[0x0C] << 8 | vga.Crtc[0x0D];

    /// <summary>Bytes por línea en cada plano (registro de offset × 2).</summary>
    static int RowBytes(VgaDevice vga) => Math.Max(1, vga.Crtc[0x13] * 2);

    #endregion

    #region Modos gráficos

    bool Render256(VgaDevice vga)
    {
        int width = Characters(vga) * 4, height = VisibleHeight(vga);
        bool changed = Resize(width, height);
        var planes = vga.Planes;
        int start = StartAddress(vga), row = RowBytes(vga);
        var pixels = Pixels;
        for (int y = 0; y < height; y++)
        {
            int line = start + y * row;
            int p = y * width;
            for (int x = 0; x < width; x++)
                pixels[p + x] = _palette256[planes[x & 3][(line + (x >> 2)) & 0xFFFF]];
        }
        return changed;
    }

    /// <summary>
    /// Modos VESA: memoria lineal empaquetada desde la dirección de inicio (VBE 4F07h, o los registros de la S3, que
    /// también fijan el ancho de línea). 256 colores con paleta o color directo de 15, 16 y 32 bits.
    /// </summary>
    bool RenderSvga(VgaDevice vga, SvgaMode mode)
    {
        bool changed = Resize(mode.Width, mode.Height);
        var memory = vga.SvgaMemory;
        var pixels = Pixels;
        const int mask = VgaDevice.SvgaMemorySize - 1;
        int start = vga.S3?.DisplayStart ?? vga.SvgaDisplayStart;
        int pitch = vga.S3?.Pitch is > 0 and var p3 ? p3 : mode.BytesPerLine;
        for (int y = 0; y < mode.Height; y++)
        {
            int line = start + y * pitch, p = y * mode.Width;
            switch (mode.BitsPerPixel)
            {
                case 8:
                    for (int x = 0; x < mode.Width; x++) pixels[p + x] = _palette256[memory[(line + x) & mask]];
                    break;
                case 15:
                case 16:
                    for (int x = 0; x < mode.Width; x++)
                    {
                        int a = (line + x * 2) & mask;
                        pixels[p + x] = DirectColor(memory[a] | memory[(a + 1) & mask] << 8, mode.BitsPerPixel);
                    }
                    break;
                default:
                    for (int x = 0; x < mode.Width; x++)
                    {
                        int a = (line + x * 4) & mask;
                        pixels[p + x] = 0xFF000000 | (uint)memory[(a + 2) & mask] << 16 | (uint)memory[(a + 1) & mask] << 8 | memory[a];
                    }
                    break;
            }
        }
        if (vga.S3 is { CursorEnabled: true } s3) DrawS3Cursor(vga, s3, mode);
        return changed;
    }

    static uint DirectColor(int value, int bits)
    {
        int r, g, b;
        if (bits == 15)
        {
            r = (value >> 10) & 0x1F; g = (value >> 5) & 0x1F; b = value & 0x1F;
            g = g << 3 | g >> 2;
        }
        else
        {
            r = (value >> 11) & 0x1F; g = (value >> 5) & 0x3F; b = value & 0x1F;
            g = g << 2 | g >> 4;
        }
        return 0xFF000000 | (uint)(r << 3 | r >> 2) << 16 | (uint)g << 8 | (uint)(b << 3 | b >> 2);
    }

    uint ColorOf(uint value, SvgaMode mode) => mode.BitsPerPixel switch
    {
        8 => _palette256[value & 0xFF],
        15 or 16 => DirectColor((int)(value & 0xFFFF), mode.BitsPerPixel),
        _ => 0xFF000000 | value & 0xFFFFFF,
    };

    /// <summary>
    /// Cursor por hardware de la S3: 64 × 64 con dos bits por píxel (AND y XOR) en grupos de 16 píxeles de 4 bytes
    /// (dos del plano AND y dos del XOR). 00 = fondo, 01 = primer plano, 10 = transparente, 11 = invertido.
    /// </summary>
    void DrawS3Cursor(VgaDevice vga, S3Trio64 s3, SvgaMode mode)
    {
        var memory = vga.SvgaMemory;
        const int mask = VgaDevice.SvgaMemorySize - 1;
        uint fore = ColorOf(s3.CursorForeground, mode), back = ColorOf(s3.CursorBackground, mode);
        int baseAddress = s3.CursorAddress;
        for (int row = s3.CursorOffsetY; row < 64; row++)
        {
            int y = s3.CursorY + row - s3.CursorOffsetY;
            if (y < 0 || y >= Height) continue;
            for (int col = s3.CursorOffsetX; col < 64; col++)
            {
                int x = s3.CursorX + col - s3.CursorOffsetX;
                if (x < 0 || x >= Width) continue;
                int group = baseAddress + row * 16 + (col / 16) * 4;
                int bit = 15 - (col & 15);
                int andPlane = memory[group & mask] << 8 | memory[(group + 1) & mask];
                int xorPlane = memory[(group + 2) & mask] << 8 | memory[(group + 3) & mask];
                bool and = (andPlane >> bit & 1) != 0, xor = (xorPlane >> bit & 1) != 0;
                ref uint pixel = ref Pixels[y * Width + x];
                pixel = (and, xor) switch
                {
                    (false, false) => back,
                    (false, true) => fore,
                    (true, true) => pixel ^ 0x00FFFFFF,
                    _ => pixel,
                };
            }
        }
    }

    bool RenderPlanar(VgaDevice vga)
    {
        int width = Characters(vga) * 8 >> ((vga.Sequencer[1] & 0x08) != 0 ? 1 : 0);
        int height = VisibleHeight(vga);
        bool changed = Resize(width, height);
        var planes = vga.Planes;
        int start = StartAddress(vga), row = RowBytes(vga);
        int enable = vga.Attribute[0x12] & 0x0F;
        var pixels = Pixels;
        for (int y = 0; y < height; y++)
        {
            int line = start + y * row;
            int p = y * width;
            for (int bx = 0; bx < (width + 7) / 8; bx++)
            {
                int offset = (line + bx) & 0xFFFF;
                int b0 = planes[0][offset], b1 = planes[1][offset], b2 = planes[2][offset], b3 = planes[3][offset];
                for (int bit = 0; bit < 8; bit++)
                {
                    int x = bx * 8 + bit;
                    if (x >= width) break;
                    int s = 7 - bit;
                    int color = ((b0 >> s) & 1) | (((b1 >> s) & 1) << 1) | (((b2 >> s) & 1) << 2) | (((b3 >> s) & 1) << 3);
                    pixels[p + x] = _palette16[color & enable];
                }
            }
        }
        return changed;
    }

    bool RenderCga4(PcMachine machine)
    {
        const int width = 320, height = 200;
        bool changed = Resize(width, height);
        var mem = machine.Memory;
        var pixels = Pixels;
        for (int y = 0; y < height; y++)
        {
            uint line = 0xB8000u + (uint)((y & 1) * 0x2000 + (y >> 1) * 80);
            for (int bx = 0; bx < 80; bx++)
            {
                byte b = mem.Read8(line + (uint)bx);
                for (int i = 0; i < 4; i++) pixels[y * width + bx * 4 + i] = _palette16[(b >> ((3 - i) * 2)) & 3];
            }
        }
        return changed;
    }

    bool RenderCga2(PcMachine machine)
    {
        const int width = 640, height = 200;
        bool changed = Resize(width, height);
        var mem = machine.Memory;
        var pixels = Pixels;
        for (int y = 0; y < height; y++)
        {
            uint line = 0xB8000u + (uint)((y & 1) * 0x2000 + (y >> 1) * 80);
            for (int bx = 0; bx < 80; bx++)
            {
                byte b = mem.Read8(line + (uint)bx);
                for (int i = 0; i < 8; i++) pixels[y * width + bx * 8 + i] = _palette16[(b >> (7 - i)) & 1];
            }
        }
        return changed;
    }

    static readonly uint[] Rgbi =
    [
        0xFF000000, 0xFF0000AA, 0xFF00AA00, 0xFF00AAAA, 0xFFAA0000, 0xFFAA00AA, 0xFFAA5500, 0xFFAAAAAA,
        0xFF555555, 0xFF5555FF, 0xFF55FF55, 0xFF55FFFF, 0xFFFF5555, 0xFFFF55FF, 0xFFFFFF55, 0xFFFFFFFF,
    ];

    /// <summary>Modos gráficos de CGA, Tandy y Hercules.</summary>
    bool RenderClassic(ClassicVideo video)
    {
        var format = video.Format;
        int bytes = video.Columns * 2; // por línea
        int perByte = format switch
        {
            ClassicFormat.SixteenColors => 2,
            ClassicFormat.FourColors or ClassicFormat.FourColorsPaired => 4,
            _ => 8,
        };
        int width = Math.Clamp(bytes * perByte, 8, 1280), height = Math.Clamp(video.Rows * video.LinesPerRow, 1, 480);
        bool changed = Resize(width, height);

        Span<uint> colors = stackalloc uint[16];
        for (int i = 0; i < 16; i++)
        {
            colors[i] = Rgbi[format switch
            {
                ClassicFormat.FourColors or ClassicFormat.TwoColors => video.CgaColor(i & 3) & 0x0F,
                ClassicFormat.Hercules => 0,
                _ => video.ColorOf(i) & 0x0F,
            }];
        }
        if (format == ClassicFormat.Hercules) // del color del fósforo que haya elegido el usuario para el texto
            (colors[0], colors[1]) = (TextBackground ?? 0xFF000000, TextForeground ?? 0xFFFFFFFF);

        var pixels = Pixels;
        for (int y = 0; y < height; y++)
        {
            int p = y * width, end = p + width;
            for (int x = 0; p < end; x++)
            {
                int b = video.GraphicsByte(x, y);
                switch (format)
                {
                    case ClassicFormat.SixteenColors:
                        pixels[p++] = colors[b >> 4];
                        pixels[p++] = colors[b & 0x0F];
                        break;
                    case ClassicFormat.FourColors:
                        for (int shift = 6; shift >= 0; shift -= 2) pixels[p++] = colors[b >> shift & 3];
                        break;
                    case ClassicFormat.FourColorsPaired:
                        int high = video.GraphicsByte(++x, y);
                        for (int bit = 7; bit >= 0; bit--) pixels[p++] = colors[b >> bit & 1 | (high >> bit & 1) << 1];
                        break;
                    default:
                        for (int bit = 7; bit >= 0; bit--) pixels[p++] = colors[b >> bit & 1];
                        break;
                }
            }
        }
        return changed;
    }

    /// <summary>
    /// Atributos de la MDA y la Hercules: no hay colores, sino normal, intenso, subrayado (color 1), inverso (70h) e
    /// invisible (00h y 08h).
    /// </summary>
    (uint Foreground, uint Background, bool Underline) MonoAttribute(byte attr)
    {
        uint dark = TextBackground ?? 0xFF000000, normal = TextForeground ?? 0xFFAAAAAA;
        uint bright = 0xFF000000;
        for (int shift = 0; shift < 24; shift += 8)
        {
            uint c = normal >> shift & 0xFF;
            bright |= (c + (255 - c) / 2) << shift;
        }
        if ((attr & 0x77) == 0) return (dark, dark, false);
        if ((attr & 0x77) == 0x70) return (dark, normal, false);
        return ((attr & 8) != 0 ? bright : normal, dark, (attr & 7) == 1);
    }

    #endregion

    #region Texto

    bool RenderText(PcMachine machine, bool blinkOn, bool cursorOn)
    {
        var mem = machine.Memory;
        var vga = machine.Vga;
        int mode = mem.Read8(0x449);

        int cols = Math.Clamp((int)mem.Read16(0x44A), 1, 132);
        int rows = Math.Clamp(mem.Read8(0x484) + 1, 1, 60);
        int charHeight = (vga.Crtc[0x09] & 0x1F) + 1;
        var classic = machine.Classic;
        bool mono = classic?.Adapter == Emu.Core.VideoAdapter.Hercules;
        if (classic != null)
        {
            // En las tarjetas con 6845 manda el chip: así salen también los modos de texto retocados (80×100...)
            (cols, rows, charHeight) = (classic.Columns, Math.Min(classic.Rows, 100), classic.LinesPerRow);
            for (int i = 0; i < 16; i++) _palette16[i] = Rgbi[classic.ColorOf(i) & 0x0F];
        }
        bool nineDots = (vga.Sequencer[1] & 1) == 0;
        int cellWidth = nineDots ? 9 : 8;
        bool changed = Resize(cols * cellWidth, rows * charHeight);
        if (TextBackground is { } background) _palette16[0] = background;
        if (TextForeground is { } foreground) _palette16[7] = foreground;

        bool blinkEnabled = classic?.Blink ?? (vga.Attribute[0x10] & 0x08) != 0;
        bool lineGraphics = (vga.Attribute[0x10] & 0x04) != 0;
        uint textBase = mode == 7 ? 0xB0000u : 0xB8000u;
        int startWord = StartAddress(vga);
        byte charMap = vga.Sequencer[3];
        int mapB = (charMap & 0x03) | ((charMap >> 2) & 0x04);       // atributo con bit 3 a 0
        int mapA = ((charMap >> 2) & 0x03) | ((charMap >> 3) & 0x04); // atributo con bit 3 a 1
        var font = vga.FontMemory;
        var pixels = Pixels;
        int width = Width;

        // Cursor de texto del ratón: la celda se dibuja con (carácter/atributo AND máscara de pantalla) XOR máscara de cursor
        var mouse = machine.Mouse;
        int mouseCell = mouse.Visible ? Math.Min(mouse.Y / 8, rows - 1) * cols + Math.Min(mouse.X / 8, cols - 1) : -1;

        for (int row = 0; row < rows; row++)
        {
            for (int col = 0; col < cols; col++)
            {
                int offset = (startWord + row * cols + col) * 2;
                uint cell = textBase + (uint)(offset & 0x7FFF);
                byte ch = classic?.TextByte(offset) ?? mem.Read8(cell);
                byte attr = classic?.TextByte(offset + 1) ?? mem.Read8(cell + 1);
                if (row * cols + col == mouseCell)
                {
                    int word = ((attr << 8 | ch) & mouse.TextScreenMask) ^ mouse.TextCursorMask;
                    ch = (byte)word;
                    attr = (byte)(word >> 8);
                }
                uint fg = _palette16[attr & 0x0F];
                uint bg = _palette16[blinkEnabled ? (attr >> 4) & 0x07 : attr >> 4];
                bool underline = false;
                if (mono) (fg, bg, underline) = MonoAttribute(attr);
                if (blinkEnabled && (attr & 0x80) != 0 && !blinkOn) fg = bg;

                int glyph = VgaDevice.FontBlockOffset((attr & 0x08) != 0 ? mapA : mapB) + ch * VgaDevice.BytesPerGlyph;
                bool extend = nineDots && lineGraphics && ch is >= 0xC0 and <= 0xDF;
                for (int y = 0; y < charHeight; y++)
                {
                    byte bits = underline && y == charHeight - 1 ? (byte)0xFF : font[glyph + y];
                    int p = (row * charHeight + y) * width + col * cellWidth;
                    for (int x = 0; x < 8; x++) pixels[p + x] = (bits & (0x80 >> x)) != 0 ? fg : bg;
                    if (nineDots) pixels[p + 8] = extend && (bits & 1) != 0 ? fg : bg;
                }
            }
        }

        // Cursor
        int cursorWord = (vga.Crtc[0x0E] << 8 | vga.Crtc[0x0F]) - startWord;
        if (cursorOn && (vga.Crtc[0x0A] & 0x20) == 0 && cursorWord >= 0 && cursorWord < rows * cols)
        {
            int crow = cursorWord / cols, ccol = cursorWord % cols;
            int start = vga.Crtc[0x0A] & 0x1F, end = Math.Min(vga.Crtc[0x0B] & 0x1F, charHeight - 1);
            int at = (startWord + cursorWord) * 2 + 1;
            byte attr = classic?.TextByte(at) ?? mem.Read8(textBase + (uint)(at & 0x7FFF));
            uint color = mono ? MonoAttribute((byte)(attr | 7)).Foreground : _palette16[attr & 0x0F];
            for (int y = start; y <= end; y++)
            {
                int p = (crow * charHeight + y) * width + ccol * cellWidth;
                for (int x = 0; x < cellWidth; x++) pixels[p + x] = color;
            }
        }

        return changed;
    }

    #endregion

    bool Resize(int width, int height)
    {
        if (width == Width && height == Height) return false;
        Width = width;
        Height = height;
        Pixels = new uint[width * height];
        Array.Fill(Pixels, 0xFF000000);
        return true;
    }

    /// <summary>Texto de la pantalla actual (modo texto), útil para pruebas y diagnósticos.</summary>
    public static string[] GetTextLines(PcMachine machine)
    {
        var mem = machine.Memory;
        if (machine.IsGraphicsMode) return [];
        int mode = mem.Read8(0x449);
        int cols = Math.Max(1, (int)mem.Read16(0x44A));
        int rows = mem.Read8(0x484) + 1;
        int startWord = machine.Vga.Crtc[0x0C] << 8 | machine.Vga.Crtc[0x0D];
        uint textBase = mode == 7 ? 0xB0000u : 0xB8000u;
        var lines = new string[rows];
        var sb = new StringBuilder(cols);
        for (int row = 0; row < rows; row++)
        {
            sb.Clear();
            for (int col = 0; col < cols; col++)
            {
                byte ch = mem.Read8(textBase + (uint)(((startWord + row * cols + col) * 2) & 0x7FFF));
                sb.Append(ch is >= 0x20 and < 0x7F ? (char)ch : ch == 0 ? ' ' : '·');
            }
            lines[row] = sb.ToString().TrimEnd();
        }
        return lines;
    }
}
