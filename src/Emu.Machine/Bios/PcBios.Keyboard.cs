using Emu.Core.X86;
namespace Emu.Machine.Bios;

/// <summary>
/// Teclado: INT 09h traduce scancodes (set 1) a pares scan/ASCII según la distribución de EE. UU.
/// y los guarda en el búfer del BIOS; INT 16h los entrega. KEYB SP sustituye la traducción como en
/// una máquina real, porque engancha INT 09h y lee el puerto 60h por su cuenta.
/// </summary>
public sealed partial class PcBios
{
    // Bits de 40:17
    const byte RightShift = 0x01, LeftShift = 0x02, CtrlFlag = 0x04, AltFlag = 0x08,
               ScrollActive = 0x10, NumActive = 0x20, CapsActive = 0x40, InsertActive = 0x80;

    /// <summary>scancode → (normal, mayúsculas, Ctrl, Alt). 0 = sin carácter.</summary>
    static readonly ushort[,] KeyTable = BuildKeyTable();

    static ushort[,] BuildKeyTable()
    {
        var t = new ushort[0x59, 4];
        void K(int sc, int normal, int shift, int ctrl, int alt)
        {
            t[sc, 0] = (ushort)normal;
            t[sc, 1] = (ushort)shift;
            t[sc, 2] = (ushort)ctrl;
            t[sc, 3] = (ushort)alt;
        }
        // Letras: ASCII minúscula, mayúscula, control y Alt (solo scancode)
        void L(int sc, char c) => K(sc, sc << 8 | c, sc << 8 | char.ToUpperInvariant(c), sc << 8 | (c - 'a' + 1), sc << 8);

        K(0x01, 0x011B, 0x011B, 0x011B, 0x0100);
        string digits = "1234567890";
        string shifted = "!@#$%^&*()";
        for (int i = 0; i < 10; i++)
            K(0x02 + i, (0x02 + i) << 8 | digits[i], (0x02 + i) << 8 | shifted[i], 0, (0x78 + i) << 8);
        t[0x03, 2] = 0x0300;  // Ctrl+2 = NUL
        t[0x07, 2] = 0x071E;  // Ctrl+6
        K(0x0C, 0x0C2D, 0x0C5F, 0x0C1F, 0x8200);
        K(0x0D, 0x0D3D, 0x0D2B, 0, 0x8300);
        K(0x0E, 0x0E08, 0x0E08, 0x0E7F, 0x0E00);
        K(0x0F, 0x0F09, 0x0F00, 0x9400, 0xA500);
        foreach (var (sc, c) in new[] { (0x10, 'q'), (0x11, 'w'), (0x12, 'e'), (0x13, 'r'), (0x14, 't'), (0x15, 'y'),
                     (0x16, 'u'), (0x17, 'i'), (0x18, 'o'), (0x19, 'p'), (0x1E, 'a'), (0x1F, 's'), (0x20, 'd'),
                     (0x21, 'f'), (0x22, 'g'), (0x23, 'h'), (0x24, 'j'), (0x25, 'k'), (0x26, 'l'), (0x2C, 'z'),
                     (0x2D, 'x'), (0x2E, 'c'), (0x2F, 'v'), (0x30, 'b'), (0x31, 'n'), (0x32, 'm') })
            L(sc, c);
        K(0x1A, 0x1A5B, 0x1A7B, 0x1A1B, 0x1A00);
        K(0x1B, 0x1B5D, 0x1B7D, 0x1B1D, 0x1B00);
        K(0x1C, 0x1C0D, 0x1C0D, 0x1C0A, 0x1C00);
        K(0x27, 0x273B, 0x273A, 0, 0x2700);
        K(0x28, 0x2827, 0x2822, 0, 0x2800);
        K(0x29, 0x2960, 0x297E, 0, 0x2900);
        K(0x2B, 0x2B5C, 0x2B7C, 0x2B1C, 0x2B00);
        K(0x33, 0x332C, 0x333C, 0, 0x3300);
        K(0x34, 0x342E, 0x343E, 0, 0x3400);
        K(0x35, 0x352F, 0x353F, 0, 0x3500);
        K(0x37, 0x372A, 0x372A, 0x9600, 0x3700);
        K(0x39, 0x3920, 0x3920, 0x3920, 0x3920);
        for (int i = 0; i < 10; i++)
            K(0x3B + i, (0x3B + i) << 8, (0x54 + i) << 8, (0x5E + i) << 8, (0x68 + i) << 8);
        // Teclado numérico: normal = navegación, mayúsculas = dígito
        K(0x47, 0x4700, 0x4737, 0x7700, 0);
        K(0x48, 0x4800, 0x4838, 0x8D00, 0);
        K(0x49, 0x4900, 0x4939, 0x8400, 0);
        K(0x4A, 0x4A2D, 0x4A2D, 0x8E00, 0x4A00);
        K(0x4B, 0x4B00, 0x4B34, 0x7300, 0);
        K(0x4C, 0x4C00, 0x4C35, 0x8F00, 0);
        K(0x4D, 0x4D00, 0x4D36, 0x7400, 0);
        K(0x4E, 0x4E2B, 0x4E2B, 0x9000, 0x4E00);
        K(0x4F, 0x4F00, 0x4F31, 0x7500, 0);
        K(0x50, 0x5000, 0x5032, 0x9100, 0);
        K(0x51, 0x5100, 0x5133, 0x7600, 0);
        K(0x52, 0x5200, 0x5230, 0x9200, 0);
        K(0x53, 0x5300, 0x532E, 0x9300, 0);
        K(0x56, 0x565C, 0x567C, 0, 0);          // tecla < > de los teclados europeos
        K(0x57, 0x8500, 0x8700, 0x8900, 0x8B00); // F11
        K(0x58, 0x8600, 0x8800, 0x8A00, 0x8C00); // F12
        return t;
    }

    static bool IsLetter(int sc) => sc is >= 0x10 and <= 0x19 or >= 0x1E and <= 0x26 or >= 0x2C and <= 0x32;
    static bool IsKeypadDigit(int sc) => sc is >= 0x47 and <= 0x53 && sc is not (0x4A or 0x4E);

    static int KeypadDigit(int sc) => sc switch
    {
        0x47 => 7, 0x48 => 8, 0x49 => 9, 0x4B => 4, 0x4C => 5, 0x4D => 6,
        0x4F => 1, 0x50 => 2, 0x51 => 3, 0x52 => 0, _ => -1,
    };

    /// <summary>Procesa un scancode recibido por la IRQ1 (valor en AL).</summary>
    void Int09()
    {
        byte sc = Cpu.AL;
        byte flags = Bda8(0x17), flags2 = Bda8(0x18), flags3 = Bda8(0x96);

        if (sc == 0xE0) { SetBda8(0x96, (byte)(flags3 | 0x02)); return; }
        if (sc == 0xE1) { SetBda8(0x96, (byte)(flags3 | 0x01)); return; }

        bool e0 = (flags3 & 0x02) != 0;
        bool e1 = (flags3 & 0x01) != 0;
        SetBda8(0x96, (byte)(flags3 & ~0x03));
        if (e1) { if ((sc & 0x7F) == 0x45) SetBda8(0x96, (byte)(Bda8(0x96) & ~0x01)); else SetBda8(0x96, (byte)(Bda8(0x96) | 0x01)); return; } // Pausa: se ignora

        bool release = (sc & 0x80) != 0;
        int code = sc & 0x7F;

        switch (code)
        {
            case 0x2A:
            case 0x36:
                if (e0) return; // mayúsculas "falsas" que acompañan a las teclas grises
                byte shiftBit = code == 0x2A ? LeftShift : RightShift;
                flags = release ? (byte)(flags & ~shiftBit) : (byte)(flags | shiftBit);
                SetBda8(0x17, flags);
                return;

            case 0x1D:
                if (e0) flags3 = SetBit(Bda8(0x96), 0x04, !release);
                else flags2 = SetBit(flags2, 0x01, !release);
                if (e0) SetBda8(0x96, flags3); else SetBda8(0x18, flags2);
                bool anyCtrl = (Bda8(0x18) & 0x01) != 0 || (Bda8(0x96) & 0x04) != 0;
                SetBda8(0x17, SetBit(flags, CtrlFlag, anyCtrl));
                return;

            case 0x38:
                if (e0) SetBda8(0x96, SetBit(Bda8(0x96), 0x08, !release));
                else SetBda8(0x18, SetBit(flags2, 0x02, !release));
                bool anyAlt = (Bda8(0x18) & 0x02) != 0 || (Bda8(0x96) & 0x08) != 0;
                SetBda8(0x17, SetBit(flags, AltFlag, anyAlt));
                if (release && !anyAlt && Bda8(0x19) != 0)
                {
                    EnqueueKey(Bda8(0x19)); // Alt + número del teclado numérico
                    SetBda8(0x19, 0);
                }
                return;

            case 0x3A: ToggleLock(release, CapsActive, 0x40); return;
            case 0x45: ToggleLock(release, NumActive, 0x20); return;
            case 0x46:
                if ((flags & CtrlFlag) != 0)
                {
                    if (release) return;
                    // Ctrl+Inter: vacía el búfer, marca la interrupción y llama a INT 1Bh
                    SetBda16(0x1C, Bda16(0x1A));
                    SetBda8(0x71, 0x80);
                    EnqueueKey(0x0000);
                    Cpu.Interrupt(0x1B);
                    return;
                }
                ToggleLock(release, ScrollActive, 0x10);
                return;
        }

        if (release) return;

        bool shift = (flags & (LeftShift | RightShift)) != 0;
        bool ctrl = (flags & CtrlFlag) != 0;
        bool alt = (flags & AltFlag) != 0;

        if (ctrl && alt && code == 0x53)
        {
            // Ctrl+Alt+Supr: reinicio en caliente
            SetBda16(0x72, 0x1234);
            Cpu.CS = RomSeg;
            Cpu.IP = _postEntry;
            return;
        }

        if (code == 0x52 && !e0 && !alt && !ctrl && (shift == ((flags & NumActive) != 0)))
            SetBda8(0x17, (byte)(flags ^ InsertActive));
        else if (code == 0x52 && e0 && !alt && !ctrl)
            SetBda8(0x17, (byte)(flags ^ InsertActive));

        if (alt && !e0 && IsKeypadDigit(code) && KeypadDigit(code) >= 0)
        {
            SetBda8(0x19, (byte)(Bda8(0x19) * 10 + KeypadDigit(code)));
            return;
        }

        ushort key = TranslateKey(code, e0, shift, ctrl, alt, flags);
        if (key != 0) EnqueueKey(key);
    }

    ushort TranslateKey(int code, bool e0, bool shift, bool ctrl, bool alt, byte flags)
    {
        if (e0)
        {
            switch (code)
            {
                case 0x1C: return alt ? (ushort)0xA600 : ctrl ? (ushort)0xE00A : (ushort)0xE00D; // Intro numérico
                case 0x35: return alt ? (ushort)0xA400 : ctrl ? (ushort)0x9500 : (ushort)0xE02F; // / numérico
                case >= 0x47 and <= 0x53 when code is not (0x4A or 0x4C or 0x4E):
                    if (alt) return (ushort)((code + 0x50) << 8);
                    if (ctrl) return (ushort)((KeyTable[code, 2] & 0xFF00) | 0xE0);
                    return (ushort)(code << 8 | 0xE0);
                default:
                    if (code >= KeyTable.GetLength(0)) return 0;
                    break;
            }
        }

        if (code >= KeyTable.GetLength(0)) return 0;
        if (alt) return KeyTable[code, 3];
        if (ctrl) return KeyTable[code, 2];

        bool useShift = shift;
        if (IsLetter(code) && (flags & CapsActive) != 0) useShift = !useShift;
        if (!e0 && IsKeypadDigit(code) && (flags & NumActive) != 0) useShift = !useShift;
        return KeyTable[code, useShift ? 1 : 0];
    }

    void ToggleLock(bool release, byte activeBit, byte heldBit)
    {
        byte flags2 = Bda8(0x18);
        if (release)
        {
            SetBda8(0x18, (byte)(flags2 & ~heldBit));
            return;
        }
        if ((flags2 & heldBit) != 0) return; // repetición automática: no vuelve a conmutar
        SetBda8(0x18, (byte)(flags2 | heldBit));
        SetBda8(0x17, (byte)(Bda8(0x17) ^ activeBit));
        SetBda8(0x97, (byte)((Bda8(0x97) & ~0x07) | ((Bda8(0x17) >> 4) & 0x07))); // LEDs
    }

    static byte SetBit(byte value, int bit, bool on) => on ? (byte)(value | bit) : (byte)(value & ~bit);

    readonly Queue<ushort> _typed = new();

    /// <summary>
    /// Teclea un texto metiéndolo directamente en el búfer de teclado de la BIOS (lo que lee INT 16h), sin pasar por
    /// INT 9: así KEYB no lo traduce y "C:\" sale igual con cualquier distribución. Como el búfer solo tiene sitio para
    /// 15 teclas, se va llenando poco a poco. Llamar desde el hilo de emulación.
    /// Teclas especiales: U+E0xx es la tecla con scancode xx y ASCII 0 (Alt+F = <see cref="AltKey"/>('F')); los
    /// caracteres de control 01h-1Ah son Ctrl+letra.
    /// </summary>
    public void TypeText(string text)
    {
        bool idle = _typed.Count == 0;
        foreach (char c in text)
        {
            if (c == CtrlBreak)
            {
                _typed.Enqueue(CtrlBreakMarker);
                continue;
            }
            if (c is >= '' and <= '')
            {
                _typed.Enqueue((ushort)((c - 0xE000) << 8));
                continue;
            }
            char basic = c is >= '\x01' and <= '\x1A' and not ('\t' or '\r' or '\n') ? (char)('a' + c - 1) : c;
            byte scan = c == '\x1B' ? (byte)0x01 : Emu.Machine.Input.UsKeyboard.ForChar(basic) is { Length: > 0 } codes
                ? codes[0] == 0x2A ? codes[1] : codes[0]
                : (byte)0;
            _typed.Enqueue((ushort)(scan << 8 | (byte)c));
        }
        if (idle) PumpTyped();
    }

    /// <summary>
    /// Pega texto de Windows tecleándolo (como el "pegar" de DOSBox): los saltos de línea son Intro y el resto va en la
    /// página de códigos 437. Llamar desde el hilo de emulación.
    /// </summary>
    public void PasteText(string text) => TypeText(Emu.Machine.Video.TextClipboard.ToTypedText(text));

    /// <summary>Hay texto pendiente de teclear (de un pegado largo, por ejemplo).</summary>
    public bool IsTyping => _typed.Count > 0;

    /// <summary>Descarta lo que quede por teclear.</summary>
    public void CancelTyping() => _typed.Clear();

    /// <summary>
    /// Ctrl+Pausa para <see cref="TypeText"/>: va como scancodes por el controlador de teclado (INT 9 → INT 1Bh, que es
    /// lo que vigilan GW-BASIC o QBasic para detener un programa). La BIOS vacía el búfer al recibirla.
    /// </summary>
    public const char CtrlBreak = '';

    const ushort CtrlBreakMarker = 0xFFFF;

    /// <summary>Alt+letra para <see cref="TypeText"/>.</summary>
    public static char AltKey(char letter) =>
        (char)(0xE000 + Emu.Machine.Input.UsKeyboard.ForChar(char.ToLowerInvariant(letter))[0]);

    string? _atPrompt;
    double _atPromptDeadline, _promptSince = -1;

    /// <summary>
    /// Teclea el texto cuando aparezca el indicador de DOS (C:\&gt;, c:\dos&gt;...) con el cursor justo detrás y
    /// se mantenga medio segundo: pensado para lanzar un programa tras reiniciar, sin escribir encima de lo que
    /// esté en pantalla ni mientras se ejecutan CONFIG.SYS y AUTOEXEC.BAT. Se descarta si no llega a tiempo.
    /// </summary>
    public void TypeTextAtPrompt(string text, double timeoutMs = 90_000)
    {
        _atPrompt = text;
        _promptSince = -1;
        _atPromptDeadline = _m.Scheduler.NowMs + timeoutMs;
        int generation = ++_promptGeneration; // una petición nueva sustituye a la anterior
        _m.Scheduler.Schedule(_m.Scheduler.MsToTicks(100), () => WaitForPrompt(generation));
    }

    int _promptGeneration;

    void WaitForPrompt(int generation)
    {
        if (_atPrompt is null || generation != _promptGeneration) return;
        double now = _m.Scheduler.NowMs;
        if (now > _atPromptDeadline)
        {
            _atPrompt = null;
            return;
        }
        if (!AtDosPrompt()) _promptSince = -1;
        else if (_promptSince < 0) _promptSince = now;
        else if (now - _promptSince >= 500)
        {
            string text = _atPrompt;
            _atPrompt = null;
            TypeText(text);
            return;
        }
        _m.Scheduler.Schedule(_m.Scheduler.MsToTicks(100), () => WaitForPrompt(generation));
    }

    /// <summary>En modo texto, la línea del cursor es "X:...&gt;" y el cursor está justo detrás, sin nada después.</summary>
    internal bool AtDosPrompt()
    {
        if (VideoMode is not (2 or 3 or 7)) return false;
        int cols = Bda16(0x4A), page = Bda8(0x62);
        ushort pos = Bda16(0x50 + page * 2);
        int col = pos & 0xFF, row = pos >> 8;
        if (col < 3 || col >= cols || _typed.Count > 0 || Bda16(0x1A) != Bda16(0x1C)) return false;
        uint line = TextBase + Bda16(0x4E) + (uint)(row * cols * 2);
        var text = new char[cols];
        for (int i = 0; i < cols; i++) text[i] = (char)Mem.Read8(line + (uint)i * 2);
        string before = new string(text, 0, col).TrimEnd();
        return before.Length >= 3 && before.Length == col && before[^1] == '>' && char.IsAsciiLetter(before[0]) && before[1] == ':'
            && new string(text, col, cols - col).Trim('\0', ' ').Length == 0;
    }

    void PumpTyped()
    {
        while (_typed.Count > 0)
        {
            if (_typed.Peek() == CtrlBreakMarker)
            {
                _typed.Dequeue();
                _m.Keyboard.EnqueueFromHost([0x1D, 0xE0, 0x46, 0xE0, 0xC6, 0x9D]); // Ctrl + Pausa (Break)
                continue;
            }
            if (!EnqueueKey(_typed.Peek())) break;
            _typed.Dequeue();
        }
        if (_typed.Count > 0) _m.Scheduler.Schedule(_m.Scheduler.MsToTicks(20), PumpTyped);
    }

    bool EnqueueKey(ushort key)
    {
        ushort head = Bda16(0x1A), tail = Bda16(0x1C);
        ushort next = (ushort)(tail + 2);
        if (next >= Bda16(0x82)) next = Bda16(0x80);
        if (next == head) return false; // búfer lleno
        Mem.Write16(0x400u + tail, key);
        SetBda16(0x1C, next);
        return true;
    }

    bool PeekKey(out ushort key)
    {
        ushort head = Bda16(0x1A);
        key = Mem.Read16(0x400u + head);
        return head != Bda16(0x1C);
    }

    void DropKey()
    {
        ushort head = (ushort)(Bda16(0x1A) + 2);
        if (head >= Bda16(0x82)) head = Bda16(0x80);
        SetBda16(0x1A, head);
    }

    /// <summary>
    /// Adapta una tecla del búfer a las funciones clásicas (AH=00h/01h): las teclas grises pierden el E0
    /// y las que solo existen en el teclado ampliado se descartan (devuelve null).
    /// </summary>
    static ushort? ToClassic(ushort key)
    {
        switch (key)
        {
            case 0xE00D: return 0x1C0D; // Intro del teclado numérico
            case 0xE00A: return 0x1C0A;
            case 0xE02F: return 0x352F; // / del teclado numérico
        }
        byte scan = (byte)(key >> 8), ascii = (byte)key;
        if (ascii == 0xE0 && scan != 0) return (ushort)(scan << 8);
        if (scan > 0x84 || key is 0x0100 or 0x0E00 or 0x1A00 or 0x1B00 or 0x2700 or 0x2800 or 0x2900 or 0x2B00
                                  or 0x3300 or 0x3400 or 0x3500 or 0x3700 or 0x4A00 or 0x4E00 or 0x1C00)
            return null;
        if (ascii == 0xF0 && scan != 0) return (ushort)(scan << 8);
        return key;
    }

    void Int16()
    {
        byte function = Cpu.AH;
        switch (function)
        {
            case 0x00:
            case 0x10:
                while (true)
                {
                    if (!PeekKey(out ushort key))
                    {
                        // Sin teclas: repetir la llamada desde el STI del stub tras la siguiente interrupción
                        Cpu.IP = _int16Entry;
                        Cpu.Halted = true;
                        return;
                    }
                    DropKey();
                    if (function == 0x10) { Cpu.AX = key; return; }
                    if (ToClassic(key) is { } classic) { Cpu.AX = classic; return; }
                }

            case 0x01:
            case 0x11:
                while (true)
                {
                    if (!PeekKey(out ushort key)) { SetCallerFlag(Cpu.ZF, true); return; }
                    if (function == 0x11) { Cpu.AX = key; SetCallerFlag(Cpu.ZF, false); return; }
                    if (ToClassic(key) is { } classic) { Cpu.AX = classic; SetCallerFlag(Cpu.ZF, false); return; }
                    DropKey();
                }

            case 0x02:
                Cpu.AL = Bda8(0x17);
                break;
            case 0x12:
            {
                Cpu.AL = Bda8(0x17);
                byte f2 = Bda8(0x18), f3 = Bda8(0x96);
                Cpu.AH = (byte)((f2 & 0x01) | (f2 & 0x02) | (f3 & 0x04) | (f3 & 0x08) | (f2 & 0x70) | (f2 & 0x04) << 5);
                break;
            }
            case 0x03: break; // ritmo de repetición
            case 0x05:
                Cpu.AL = EnqueueKey(Cpu.CX) ? (byte)0 : (byte)1;
                break;
            case 0x09: Cpu.AL = 0x30; break; // soporta 0Ah y funciones ampliadas
            case 0x0A: Cpu.BX = 0x41AB; break; // teclado MF2
        }
    }
}
