namespace Emu.Machine.Input;

/// <summary>
/// Teclas del teclado del PC por su nombre (posición física, distribución de EE. UU.), con su scancode del juego 1.
/// Se usan para asignar teclas a los botones del mando. Los scancodes de 2 bytes llevan el prefijo E0.
/// </summary>
public static class PcKeys
{
    /// <summary>Nombre → scancode al pulsar (sin el bit 7). Los de más de 0xFF llevan E0 delante (0xE048 = E0 48).</summary>
    public static readonly IReadOnlyDictionary<string, int> Codes = Build();

    /// <summary>Nombres en el orden en que se ofrecen.</summary>
    public static readonly IReadOnlyList<string> Names = [.. Codes.Keys];

    static Dictionary<string, int> Build()
    {
        var keys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["Arriba"] = 0xE048, ["Abajo"] = 0xE050, ["Izquierda"] = 0xE04B, ["Derecha"] = 0xE04D,
            ["Intro"] = 0x1C, ["Esc"] = 0x01, ["Espacio"] = 0x39, ["Tab"] = 0x0F, ["Retroceso"] = 0x0E,
            ["Ctrl"] = 0x1D, ["Alt"] = 0x38, ["Mayús"] = 0x2A, ["Mayús derecha"] = 0x36,
            ["Insert"] = 0xE052, ["Supr"] = 0xE053, ["Inicio"] = 0xE047, ["Fin"] = 0xE04F,
            ["Re Pág"] = 0xE049, ["Av Pág"] = 0xE051,
        };
        for (int i = 0; i < 10; i++) keys[$"F{i + 1}"] = 0x3B + i;
        keys["F11"] = 0x57;
        keys["F12"] = 0x58;
        const string letters = "QWERTYUIOP", letters2 = "ASDFGHJKL", letters3 = "ZXCVBNM";
        for (int i = 0; i < letters.Length; i++) keys[letters[i].ToString()] = 0x10 + i;
        for (int i = 0; i < letters2.Length; i++) keys[letters2[i].ToString()] = 0x1E + i;
        for (int i = 0; i < letters3.Length; i++) keys[letters3[i].ToString()] = 0x2C + i;
        for (int i = 1; i <= 9; i++) keys[i.ToString()] = 0x01 + i;
        keys["0"] = 0x0B;
        keys["Teclado numérico 5"] = 0x4C;
        keys["Teclado numérico +"] = 0x4E;
        keys["Teclado numérico -"] = 0x4A;
        return keys;
    }

    /// <summary>Bytes que manda el teclado al pulsar o soltar la tecla <paramref name="name"/> (null si no existe).</summary>
    public static byte[]? Scancodes(string name, bool release)
    {
        if (!Codes.TryGetValue(name, out int code)) return null;
        byte b = (byte)((code & 0x7F) | (release ? 0x80 : 0));
        return code > 0xFF ? [0xE0, b] : [b];
    }
}
