using System.Buffers.Binary;
using System.Text;
using Emu.Storage;
using Emu.Storage.Fat;

namespace Emu.Machine.Video;

/// <summary>
/// Fuentes de la ROM de vídeo (8x16, 8x14 y 8x8, 256 caracteres de la página de códigos 437).
/// No se distribuye ninguna fuente: se extraen del EGA.CPI de la propia imagen de MS-DOS o,
/// en su defecto, de las fuentes de mapa de bits de Windows.
/// </summary>
public sealed class FontSet
{
    public FontSet(byte[] font8x16, byte[] font8x14, byte[] font8x8, string source)
    {
        if (font8x16.Length != 4096 || font8x14.Length != 3584 || font8x8.Length != 2048)
            throw new ArgumentException("Tamaños de fuente incorrectos.");
        Font8x16 = font8x16;
        Font8x14 = font8x14;
        Font8x8 = font8x8;
        Source = source;
    }

    public byte[] Font8x16 { get; }
    public byte[] Font8x14 { get; }
    public byte[] Font8x8 { get; }

    /// <summary>De dónde salió la fuente (para mostrarlo en la interfaz).</summary>
    public string Source { get; }

    public static FontSet Blank() => new(new byte[4096], new byte[3584], new byte[2048], T("vacía"));

    /// <summary>
    /// Obtiene las fuentes: caché en <paramref name="cacheDir"/>, si no EGA.CPI de los discos indicados,
    /// si no las fuentes de Windows, y como último recurso una fuente vacía.
    /// </summary>
    public static FontSet Load(IEnumerable<IBlockDevice> disks, string? cacheDir)
    {
        string? cacheFile = cacheDir is null ? null : Path.Combine(cacheDir, "cp437.fnt");
        if (cacheFile != null && File.Exists(cacheFile))
        {
            var data = File.ReadAllBytes(cacheFile);
            if (data.Length == 4096 + 3584 + 2048)
                return new FontSet(data[..4096], data[4096..7680], data[7680..], T("EGA.CPI (caché)"));
        }

        foreach (var disk in disks)
        {
            try
            {
                var volume = FatVolume.Open(disk);
                var cpi = volume?.ReadFile(@"\DOS\EGA.CPI") ?? volume?.ReadFile(@"\EGA.CPI");
                if (cpi is null || FromCpi(cpi, 437) is not { } font) continue;
                if (cacheFile != null)
                {
                    Directory.CreateDirectory(cacheDir!);
                    File.WriteAllBytes(cacheFile, [.. font.Font8x16, .. font.Font8x14, .. font.Font8x8]);
                }
                return font;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
            {
                // Imagen ilegible: se prueba la siguiente fuente
            }
        }

        return FromWindowsFonts(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts"))
               ?? Blank();
    }

    /// <summary>Extrae las fuentes de pantalla de una página de códigos de un fichero CPI (formato FONT).</summary>
    public static FontSet? FromCpi(byte[] cpi, int codepage)
    {
        if (cpi.Length < 0x19 || cpi[0] != 0xFF || Encoding.ASCII.GetString(cpi, 1, 7) != "FONT   ") return null;

        int infoOffset = BinaryPrimitives.ReadInt32LittleEndian(cpi.AsSpan(0x13));
        int count = BinaryPrimitives.ReadUInt16LittleEndian(cpi.AsSpan(infoOffset));
        int entry = infoOffset + 2;

        for (int i = 0; i < count && entry > 0 && entry + 0x1C <= cpi.Length; i++)
        {
            int next = BinaryPrimitives.ReadInt32LittleEndian(cpi.AsSpan(entry + 2));
            int deviceType = BinaryPrimitives.ReadUInt16LittleEndian(cpi.AsSpan(entry + 6));
            int cp = BinaryPrimitives.ReadUInt16LittleEndian(cpi.AsSpan(entry + 0x10));
            int fontInfo = BinaryPrimitives.ReadInt32LittleEndian(cpi.AsSpan(entry + 0x18));

            if (deviceType == 1 && cp == codepage)
            {
                byte[]? f16 = null, f14 = null, f8 = null;
                int fonts = BinaryPrimitives.ReadUInt16LittleEndian(cpi.AsSpan(fontInfo + 2));
                int p = fontInfo + 6;
                for (int f = 0; f < fonts; f++)
                {
                    int height = cpi[p], width = cpi[p + 1];
                    int chars = BinaryPrimitives.ReadUInt16LittleEndian(cpi.AsSpan(p + 4));
                    int size = height * chars * ((width + 7) / 8);
                    p += 6;
                    if (width == 8 && chars == 256 && p + size <= cpi.Length)
                    {
                        var data = cpi.AsSpan(p, size).ToArray();
                        switch (height)
                        {
                            case 16: f16 = data; break;
                            case 14: f14 = data; break;
                            case 8: f8 = data; break;
                        }
                    }
                    p += size;
                }
                if (f16 is null) return null;
                return new FontSet(f16, f14 ?? Resize(f16, 16, 14), f8 ?? Resize(f16, 16, 8), T($"EGA.CPI (página {codepage})"));
            }
            entry = next;
        }
        return null;
    }

    /// <summary>Alternativa: Terminal 8x12 (vgaoem.fon) centrada en 16/14 líneas y 8x8 (cga80woa.fon).</summary>
    public static FontSet? FromWindowsFonts(string fontsDir)
    {
        var f12 = ReadFon(Path.Combine(fontsDir, "vgaoem.fon"), 8, 12);
        if (f12 is null) return null;
        var f8 = ReadFon(Path.Combine(fontsDir, "cga80woa.fon"), 8, 8) ?? Resize(f12, 12, 8);
        return new FontSet(Pad(f12, 12, 16), Pad(f12, 12, 14), f8, "Windows (vgaoem.fon)");
    }

    /// <summary>Lee una fuente de mapa de bits de un fichero .fon (ejecutable NE con recursos FNT v2/v3).</summary>
    static byte[]? ReadFon(string path, int width, int height)
    {
        if (!File.Exists(path)) return null;
        var d = File.ReadAllBytes(path);
        int ne = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(0x3C));
        if (ne <= 0 || ne + 0x40 > d.Length || d[ne] != 'N' || d[ne + 1] != 'E') return null;
        int table = ne + BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(ne + 0x24));
        int shift = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(table));
        int p = table + 2;

        while (p + 8 <= d.Length)
        {
            int type = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(p));
            if (type == 0) break;
            int count = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(p + 2));
            p += 8;
            for (int i = 0; i < count; i++, p += 12)
            {
                if (type != 0x8008) continue;
                int font = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(p)) << shift;
                int version = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(font));
                int w = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(font + 0x56));
                int h = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(font + 0x58));
                if (w != width || h != height) continue;

                int first = d[font + 0x5F], last = d[font + 0x60];
                int glyphTable = font + (version == 0x300 ? 0x94 : 0x76);
                int entrySize = version == 0x300 ? 6 : 4;
                var result = new byte[256 * height];
                for (int c = first; c <= last; c++)
                {
                    int e = glyphTable + (c - first) * entrySize;
                    int offset = version == 0x300
                        ? BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(e + 2))
                        : BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(e + 2));
                    d.AsSpan(font + offset, height).CopyTo(result.AsSpan(c * height));
                }
                return result;
            }
        }
        return null;
    }

    static byte[] Pad(byte[] font, int from, int to)
    {
        var result = new byte[256 * to];
        int top = (to - from) / 2;
        for (int c = 0; c < 256; c++) font.AsSpan(c * from, from).CopyTo(result.AsSpan(c * to + top));
        return result;
    }

    static byte[] Resize(byte[] font, int from, int to)
    {
        var result = new byte[256 * to];
        for (int c = 0; c < 256; c++)
            for (int y = 0; y < to; y++)
                result[c * to + y] = font[c * from + y * from / to];
        return result;
    }
}
