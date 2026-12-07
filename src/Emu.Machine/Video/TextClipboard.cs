using System.Text;

namespace Emu.Machine.Video;

/// <summary>
/// Texto de la pantalla para el portapapeles y del portapapeles para DOS, con la página de códigos 437 completa
/// (la de la fuente de la VGA): los caracteres de dibujo de cuadros, las letras acentuadas y los símbolos 01h-1Fh.
/// </summary>
public static class TextClipboard
{
    const string Low = " ☺☻♥♦♣♠•◘○◙♂♀♪♫☼►◄↕‼¶§▬↨↑↓→←∟↔▲▼";
    const string High =
        "ÇüéâäàåçêëèïîìÄÅÉæÆôöòûùÿÖÜ¢£¥₧ƒáíóúñÑªº¿⌐¬½¼¡«»" +
        "░▒▓│┤╡╢╖╕╣║╗╝╜╛┐└┴┬├─┼╞╟╚╔╩╦╠═╬╧╨╤╥╙╘╒╓╫╪┘┌█▄▌▐▀" +
        "αßΓπΣσµτΦΘΩδ∞φε∩≡±≥≤⌠⌡÷≈°∙·√ⁿ²■ ";

    static readonly Dictionary<char, byte> FromUnicode = BuildReverse();

    static Dictionary<char, byte> BuildReverse()
    {
        var map = new Dictionary<char, byte>();
        for (int i = 0x80; i < 0x100; i++) map.TryAdd(High[i - 0x80], (byte)i);
        map['⌂'] = 0x7F;
        // Equivalencias de la tipografía de Windows que no existen en DOS
        foreach (var (from, to) in new[] { ('‘', '\''), ('’', '\''), ('“', '"'), ('”', '"'), ('–', '-'), ('—', '-'), ('€', 'E'), (' ', ' ') })
            map[from] = (byte)to;
        return map;
    }

    /// <summary>Carácter Unicode de un byte de la pantalla.</summary>
    public static char ToUnicode(byte b) => b switch
    {
        < 0x20 => Low[b],
        0x7F => '⌂',
        < 0x80 => (char)b,
        _ => High[b - 0x80],
    };

    /// <summary>Byte de la página 437 para un carácter, o null si no tiene equivalente.</summary>
    public static byte? ToDos(char c) => c switch
    {
        >= ' ' and < '\x7F' => (byte)c,
        _ => FromUnicode.TryGetValue(c, out byte b) ? b : null,
    };

    /// <summary>Columnas y filas del modo de texto actual (null en modo gráfico).</summary>
    public static (int Columns, int Rows)? TextSize(PcMachine machine)
    {
        if ((machine.Vga.Graphics[6] & 1) != 0) return null;
        var mem = machine.Memory;
        return (Math.Clamp((int)mem.Read16(0x44A), 1, 132), Math.Clamp(mem.Read8(0x484) + 1, 1, 60));
    }

    /// <summary>
    /// Texto de un rectángulo de la pantalla (columnas y filas inclusivas), una línea por fila y sin los espacios
    /// finales. Sin rectángulo, la pantalla entera sin las líneas vacías del final.
    /// </summary>
    public static string GetText(PcMachine machine, int left = 0, int top = 0, int right = int.MaxValue, int bottom = int.MaxValue)
    {
        if (TextSize(machine) is not var (cols, rows)) return "";
        var mem = machine.Memory;
        int mode = mem.Read8(0x449);
        int startWord = machine.Vga.Crtc[0x0C] << 8 | machine.Vga.Crtc[0x0D];
        uint textBase = mode == 7 ? 0xB0000u : 0xB8000u;
        right = Math.Min(right, cols - 1);
        bottom = Math.Min(bottom, rows - 1);
        var lines = new List<string>();
        var sb = new StringBuilder();
        for (int row = Math.Max(0, top); row <= bottom; row++)
        {
            sb.Clear();
            for (int col = Math.Max(0, left); col <= right; col++)
                sb.Append(ToUnicode(mem.Read8(textBase + (uint)(((startWord + row * cols + col) * 2) & 0x7FFF))));
            lines.Add(sb.ToString().TrimEnd());
        }
        while (lines.Count > 1 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// Convierte texto de Windows a lo que se teclea en DOS: saltos de línea como Intro, tabuladores, y los demás
    /// caracteres en la página 437 (los que no existen se cambian por "?"; los de control se omiten).
    /// </summary>
    public static string ToTypedText(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r')
            {
                sb.Append('\r');
                if (i + 1 < text.Length && text[i + 1] == '\n') i++;
            }
            else if (c == '\n') sb.Append('\r');
            else if (c == '\t') sb.Append('\t');
            else if (c < ' ' || char.IsLowSurrogate(c)) continue;
            else sb.Append(ToDos(c) is byte b ? (char)b : '?');
        }
        return sb.ToString();
    }
}
