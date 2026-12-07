namespace Emu.Machine.Input;

/// <summary>
/// Convierte texto en scancodes (set 1) de un teclado de EE. UU., para automatizar pruebas.
/// Ojo: si DOS tiene cargado KEYB SP, las teclas se interpretan con la distribución española
/// (por ejemplo, la tecla de '/' produce '-').
/// </summary>
public static class UsKeyboard
{
    const string Row1 = "1234567890-=", Row2 = "qwertyuiop[]", Row3 = "asdfghjkl;'`", Row4 = @"\zxcvbnm,./";
    const string Row1S = "!@#$%^&*()_+", Row2S = "QWERTYUIOP{}", Row3S = "ASDFGHJKL:\"~", Row4S = "|ZXCVBNM<>?";

    /// <summary>Pulsación y liberación de la tecla que produce <paramref name="c"/> (vacío si no hay).</summary>
    public static byte[] ForChar(char c)
    {
        if (c is '\n' or '\r') return [0x1C, 0x9C];
        if (c == ' ') return [0x39, 0xB9];
        if (c == '\t') return [0x0F, 0x8F];
        foreach (var (plain, shifted, first) in new[] { (Row1, Row1S, 0x02), (Row2, Row2S, 0x10), (Row3, Row3S, 0x1E), (Row4, Row4S, 0x2B) })
        {
            int i = plain.IndexOf(c);
            if (i >= 0) return [(byte)(first + i), (byte)(first + i + 0x80)];
            i = shifted.IndexOf(c);
            if (i >= 0) return [0x2A, (byte)(first + i), (byte)(first + i + 0x80), 0xAA];
        }
        return [];
    }

    public static byte[] ForText(string text) => text.SelectMany(ForChar).ToArray();
}
