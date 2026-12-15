namespace Emu.Machine.Bios;

/// <summary>INT 10h: servicios de vídeo (modo texto; los gráficos llegan en la Fase 6).</summary>
public sealed partial class PcBios
{
    int VideoMode => Bda8(0x49);
    Emu.Core.VideoAdapter Adapter => _m.Options.Video;
    bool IsVgaOrBetter => Adapter is Emu.Core.VideoAdapter.Svga or Emu.Core.VideoAdapter.Vga or Emu.Core.VideoAdapter.S3Trio64;
    bool IsClassic => _m.Classic != null;
    bool HasVesa => Adapter is Emu.Core.VideoAdapter.Svga or Emu.Core.VideoAdapter.S3Trio64;
    int Columns => Math.Max(1, (int)Bda16(0x4A));
    int Rows => Bda8(0x84) + 1;
    int PageSize => Bda16(0x4C);
    int ActivePage => Bda8(0x62);
    int CharHeight => Math.Max(1, (int)Bda8(0x85));
    uint TextBase => VideoMode == 7 ? 0xB0000u : 0xB8000u;

    /// <summary>Modo de texto (0-3, 7). Los modos gráficos no escriben en el búfer de texto.</summary>
    public static bool IsTextMode(int mode) => mode is <= 3 or 7;

    uint CellAddress(int page, int row, int col) =>
        TextBase + (uint)(page * PageSize) + (uint)((row * Columns + col) * 2);

    (int Row, int Col) GetCursor(int page) => (Bda8(0x51 + page * 2), Bda8(0x50 + page * 2));

    void SetCursor(int page, int row, int col)
    {
        SetBda8(0x50 + page * 2, (byte)col);
        SetBda8(0x51 + page * 2, (byte)row);
        if (page == ActivePage) UpdateHardwareCursor();
    }

    void UpdateHardwareCursor()
    {
        int page = ActivePage;
        var (row, col) = GetCursor(page);
        int pos = page * PageSize / 2 + row * Columns + col;
        _m.Vga.Crtc[0x0E] = (byte)(pos >> 8);
        _m.Vga.Crtc[0x0F] = (byte)pos;
    }

    static readonly bool TraceInt10 = Environment.GetEnvironmentVariable("EMU_TRACE_INT10") == "1";

    #region Reescritura de los registros de la VGA con OUT (V86)

    readonly Queue<(ushort Port, byte Value, bool Read)> _vgaReplay = new();
    readonly byte[] _vgaBefore = new byte[1 + 5 + 0x19 + 9 + 0x15];

    void Int10()
    {
        // Solo en V86: en modo real nadie atrapa los puertos y basta con haberlos escrito desde aquí
        bool v86 = Cpu.Virtual8086 && IsVgaOrBetter && _m.Vga.Svga == null;
        if (v86) SnapshotVga(_vgaBefore);
        byte ah = Cpu.AH;
        Int10Service();
        if (v86 && _m.Vga.Svga == null) QueueVgaReplay(full: ah == 0x00);
    }

    void SnapshotVga(Span<byte> s)
    {
        var vga = _m.Vga;
        s[0] = vga.MiscOutput;
        vga.Sequencer.AsSpan(0, 5).CopyTo(s[1..]);
        vga.Crtc.AsSpan(0, 0x19).CopyTo(s[6..]);
        vga.Graphics.AsSpan(0, 9).CopyTo(s[0x1F..]);
        vga.Attribute.AsSpan(0, 0x15).CopyTo(s[0x28..]);
    }

    /// <summary>
    /// Pone en cola los OUT que dejan la VGA como está ahora: todos los registros tras un cambio de modo y solo los
    /// que han cambiado en los demás servicios. La ROM los ejecuta al volver (ver el vector 10h en el POST).
    /// </summary>
    void QueueVgaReplay(bool full)
    {
        var now = new byte[_vgaBefore.Length];
        SnapshotVga(now);
        bool Changed(int i) => full || now[i] != _vgaBefore[i];
        void Out(int port, int value) => _vgaReplay.Enqueue(((ushort)port, (byte)value, false));

        bool seq = false;
        for (int i = 1; i < 5; i++) seq |= Changed(1 + i);
        if (seq || Changed(0))
        {
            Out(0x3C4, 0); Out(0x3C5, 0x01); // reinicio síncrono mientras cambian el reloj y el secuenciador
            if (Changed(0)) Out(0x3C2, now[0]);
            for (int i = 1; i < 5; i++)
                if (Changed(1 + i)) { Out(0x3C4, i); Out(0x3C5, now[1 + i]); }
            Out(0x3C4, 0); Out(0x3C5, 0x03);
        }

        int crtcPort = (now[0] & 1) != 0 ? 0x3D4 : 0x3B4;
        bool crtc = false, locked = false;
        for (int i = 0; i < 0x19; i++)
        {
            if (!Changed(6 + i)) continue;
            if (!crtc && i < 8 && (_vgaBefore[6 + 0x11] & 0x80) != 0 && !full) locked = true;
            crtc = true;
        }
        if (crtc)
        {
            // los registros 0-7 están protegidos mientras el bit 7 del 11h esté puesto
            if (full || locked) { Out(crtcPort, 0x11); Out(crtcPort + 1, now[6 + 0x11] & 0x7F); }
            for (int i = 0; i < 0x19; i++)
                if (Changed(6 + i)) { Out(crtcPort, i); Out(crtcPort + 1, now[6 + i]); }
            if (locked && !Changed(6 + 0x11)) { Out(crtcPort, 0x11); Out(crtcPort + 1, now[6 + 0x11]); }
        }

        for (int i = 0; i < 9; i++)
            if (Changed(0x1F + i)) { Out(0x3CE, i); Out(0x3CF, now[0x1F + i]); }

        bool attr = false;
        for (int i = 0; i < 0x15; i++) attr |= Changed(0x28 + i);
        if (attr)
        {
            _vgaReplay.Enqueue(((ushort)(crtcPort + 6), 0, true)); // leer 3DAh pone el biestable en «índice»
            for (int i = 0; i < 0x15; i++)
                if (Changed(0x28 + i)) { Out(0x3C0, i); Out(0x3C0, now[0x28 + i]); }
            Out(0x3C0, 0x20); // la paleta vuelve a la pantalla
        }
    }

    void VgaReplayPending() => Cpu.SetFlag(Emu.Core.X86.Cpu.ZF, _vgaReplay.Count == 0);

    void VgaReplayNext()
    {
        if (!_vgaReplay.TryDequeue(out var w)) { Cpu.SetFlag(Emu.Core.X86.Cpu.ZF, true); return; }
        Cpu.DX = w.Port;
        Cpu.AL = w.Value;
        Cpu.SetFlag(Emu.Core.X86.Cpu.ZF, false);
        Cpu.SetFlag(Emu.Core.X86.Cpu.CF, w.Read);
    }

    #endregion

    void Int10Service()
    {
        byte ah = Cpu.AH;
        if (TraceInt10 && ah is not (0x02 or 0x03 or 0x06 or 0x07 or 0x08 or 0x09 or 0x0E))
            Console.Error.WriteLine($"[int10] AX={Cpu.AX:X4} BX={Cpu.BX:X4} CX={Cpu.CX:X4} DX={Cpu.DX:X4} ES={Cpu.ES:X4}");
        switch (ah)
        {
            case 0x00:
                SetVideoMode(Cpu.AL);
                Cpu.AL = (byte)(Cpu.AL is 6 ? 0x3F : 0x30);
                break;
            case 0x01: SetCursorShape(Cpu.CH, Cpu.CL); break;
            case 0x02: SetCursor(Cpu.BH & 7, Cpu.DH, Cpu.DL); break;
            case 0x03:
            {
                var (row, col) = GetCursor(Cpu.BH & 7);
                Cpu.DH = (byte)row;
                Cpu.DL = (byte)col;
                Cpu.CX = Bda16(0x60);
                break;
            }
            case 0x04: Cpu.AH = 0; break; // lápiz óptico
            case 0x05 when Cpu.AL >= 0x80 && Adapter == Emu.Core.VideoAdapter.Tandy: TandyPages(); break;
            case 0x05: SelectPage(Cpu.AL & 7); break;
            case 0x06:
            case 0x07:
                Scroll(up: ah == 0x06, Cpu.AL, Cpu.BH, Cpu.CH, Cpu.CL, Cpu.DH, Cpu.DL, ActivePage);
                break;
            case 0x08:
            {
                if (!IsTextMode(VideoMode)) { Cpu.AX = 0; break; }
                int page = Cpu.BH & 7;
                var (row, col) = GetCursor(page);
                Cpu.AX = Mem.Read16(CellAddress(page, row, col));
                break;
            }
            case 0x09: WriteCharacters(Cpu.AL, Cpu.BL, Cpu.CX, Cpu.BH & 7, withAttribute: true); break;
            case 0x0A: WriteCharacters(Cpu.AL, Cpu.BL, Cpu.CX, Cpu.BH & 7, withAttribute: false); break;
            case 0x0B: SetCgaPalette(Cpu.BH, Cpu.BL); break;
            case 0x0C: PutPixel(Cpu.CX, Cpu.DX, Cpu.AL); break;
            case 0x0D: Cpu.AL = GetPixel(Cpu.CX, Cpu.DX); break;
            case 0x0E: Teletype(Cpu.AL, ActivePage, attribute: IsTextMode(VideoMode) ? -1 : Cpu.BL); break;
            case 0x0F:
                Cpu.AL = (byte)(VideoMode | (Bda8(0x87) & 0x80));
                Cpu.AH = (byte)Columns;
                Cpu.BH = (byte)ActivePage;
                break;
            case 0x10: // EGA: solo las funciones 00h-03h (las de 07h en adelante, del DAC, son de la VGA)
                if (IsVgaOrBetter || (Adapter == Emu.Core.VideoAdapter.Ega && Cpu.AL <= 0x03)) PaletteFunctions();
                else if (Adapter == Emu.Core.VideoAdapter.Tandy) TandyPalette();
                break;
            case 0x11: if (!IsClassic) FontFunctions(); break;
            case 0x12: // la CGA no la tiene (BL se queda en 10h: "no hay EGA"); la EGA solo la información (BL=10h)
                if (IsVgaOrBetter || (Adapter == Emu.Core.VideoAdapter.Ega && Cpu.BL == 0x10)) AlternateSelect();
                break;
            case 0x13: WriteStringFunction(); break;
            case 0x1A when IsVgaOrBetter: // combinación de pantallas: solo VGA (así distinguen los juegos VGA de EGA)
                if (Cpu.AL == 0)
                {
                    Cpu.AL = 0x1A;
                    Cpu.BX = 0x0008; // VGA en color, sin pantalla secundaria
                }
                else if (Cpu.AL == 1) Cpu.AL = 0x1A;
                break;
            case 0x1B when IsVgaOrBetter:
                if (Cpu.BX == 0) WriteVideoState((uint)(Cpu.ES << 4) + Cpu.DI);
                break;
            case 0x4F when HasVesa: Vesa(); break;
        }
    }

    /// <summary>
    /// INT 10h AH=1Bh: bloque de 64 bytes con el estado de vídeo y un puntero a la tabla de funcionalidad
    /// estática. Programas como QBasic la consultan para saber qué modos admite el adaptador.
    /// </summary>
    void WriteVideoState(uint addr)
    {
        var mode = VgaModes.Get(VideoMode, Adapter);
        Span<byte> s = stackalloc byte[64];
        s.Clear();
        BitConverter.TryWriteBytes(s[0x00..], (ushort)VideoFunctionalityTable);
        BitConverter.TryWriteBytes(s[0x02..], RomSeg);
        s[0x04] = (byte)VideoMode;
        BitConverter.TryWriteBytes(s[0x05..], Bda16(0x4A));          // columnas
        BitConverter.TryWriteBytes(s[0x07..], Bda16(0x4C));          // tamaño de página
        BitConverter.TryWriteBytes(s[0x09..], Bda16(0x4E));          // inicio de la página
        for (int i = 0; i < 16; i++) s[0x0B + i] = Bda8(0x50 + i);   // posiciones del cursor
        s[0x1B] = Bda8(0x60);                                        // línea final del cursor
        s[0x1C] = Bda8(0x61);                                        // línea inicial
        s[0x1D] = Bda8(0x62);                                        // página activa
        BitConverter.TryWriteBytes(s[0x1E..], Bda16(0x63));          // puerto del CRTC
        s[0x20] = Bda8(0x65);
        s[0x21] = Bda8(0x66);
        s[0x22] = (byte)(Bda8(0x84) + 1);                            // filas
        BitConverter.TryWriteBytes(s[0x23..], (ushort)CharHeight);
        s[0x25] = 0x08;                                              // VGA en color
        s[0x26] = 0x00;
        ushort colors = mode?.Kind switch
        {
            VideoKind.Linear256 => 256, VideoKind.Cga4 => 4, VideoKind.Cga2 => 2,
            _ => (ushort)(VideoMode == 7 || VideoMode == 0x0F ? 0 : 16),
        };
        BitConverter.TryWriteBytes(s[0x27..], colors);
        s[0x29] = (byte)(mode?.Number switch { null => 1, 0x0D => 8, 0x0E => 4, 0x10 => 2, _ => mode.IsText ? 8 : 1 }); // páginas
        int lines = mode?.Height switch { 200 => 0, 350 => 1, 480 => 3, _ => 2 };
        s[0x2A] = (byte)(mode is { IsText: true } ? (mode.Number == 7 ? 1 : 2) : lines);
        s[0x2B] = 0;
        s[0x2C] = 0;
        s[0x2D] = (byte)(Bda8(0x89) & 0x0F | 0x20);                   // bit 5: parpadeo activo
        s[0x31] = 0x03;                                              // 256 KB de memoria de vídeo
        s[0x32] = 0x00;
        for (int i = 0; i < 64; i++) Mem.Write8(addr + (uint)i, s[i]);
        Cpu.AL = 0x1B;
    }

    /// <summary>
    /// Fija un modo de vídeo programando la VGA con la tabla de la BIOS, carga el DAC y la fuente,
    /// y borra la memoria (salvo con el bit 7 del modo). Los modos que no existen se ignoran, como en una VGA.
    /// </summary>
    public void SetVideoMode(byte requested)
    {
        int number = requested & 0x7F;
        bool clear = (requested & 0x80) == 0;
        if (Adapter == Emu.Core.VideoAdapter.Hercules) number = 7; // con un monitor monocromo no hay otro
        if (VgaModes.Get(number, Adapter) is not { } mode) return;
        var vga = _m.Vga;
        vga.Svga = null; // vuelta a un modo VGA estándar
        _m.S3?.ResetExtended();

        vga.Program(mode.Misc, mode.Sequencer, mode.Crtc, mode.Graphics, mode.Attribute);
        _m.Classic?.SetMode(number);
        vga.PelMask = 0xFF;
        switch (mode.Dac)
        {
            case DacPreset.Cga: vga.LoadCgaDac(); break;
            case DacPreset.Vga256: vga.LoadDefault256Dac(); break;
            default: vga.LoadEgaDac(); break;
        }

        SetBda8(0x49, (byte)number);
        SetBda16(0x4A, (ushort)mode.Columns);
        SetBda16(0x4C, mode.PageSize);
        SetBda16(0x4E, 0);
        for (int i = 0x50; i < 0x60; i++) SetBda8(i, 0);
        SetBda8(0x62, 0);
        SetBda16(0x63, (ushort)(number == 7 ? 0x3B4 : 0x3D4));
        SetBda8(0x65, (byte)(number switch { 0 => 0x2C, 1 => 0x28, 2 => 0x2D, 3 or 7 => 0x29, 4 or 5 => 0x2A, 6 => 0x1E, _ => 0x29 }));
        SetBda8(0x66, 0x30); // registro de color CGA: paleta 1, intensidad
        if (_m.Classic is { } classic)
        {
            SetBda8(0x65, classic.ModeControl);
            SetBda8(0x66, classic.ColorSelect);
        }
        SetBda8(0x84, (byte)(mode.Rows - 1));
        SetBda8(0x85, (byte)mode.CharHeight);
        // En estos bytes miran los programas si hay una EGA (87h) o una VGA (89h)
        SetBda8(0x87, (byte)(IsClassic ? 0 : clear ? 0x60 : 0xE0));
        SetBda8(0x88, (byte)(IsClassic ? 0 : 0xF9));
        SetBda8(0x89, (byte)(IsClassic ? 0 : 0x51));
        SetBda16(0x60, (ushort)(mode.IsText ? 0x0607 : 0x0000));

        // INT 43h: fuente de los caracteres en modo gráfico, según la altura de celda del modo
        SetVector(0x43, RomSeg, mode.CharHeight switch { 14 => Font14Offset, 16 => Font16Offset, _ => Font8Offset });

        if (mode.IsText) vga.LoadFont(0, 0, 256, mode.CharHeight, mode.CharHeight switch { 8 => _fonts.Font8x8, 14 => _fonts.Font8x14, _ => _fonts.Font8x16 });
        MouseModeChanged();
        if (!clear) return;

        switch (mode.Kind)
        {
            case VideoKind.Text:
                for (uint a = 0; a < 0x8000; a += 2) Mem.Write16(mode.MemoryBase + a, 0x0720);
                break;
            case VideoKind.Cga4 or VideoKind.Cga2 when Adapter != Emu.Core.VideoAdapter.Tandy:
                Mem.Ram.AsSpan(0xB8000, 0x8000).Clear();
                break;
            case VideoKind.Cga4 or VideoKind.Cga2 or VideoKind.Tandy16 or VideoKind.Tandy4: // por la ventana de la página activa
                for (uint a = 0; a < 0x8000; a += 2) Mem.Write16(0xB8000 + a, 0);
                break;
            default:
                vga.ClearPlanes();
                break;
        }
    }

    void SetCursorShape(byte start, byte end)
    {
        SetBda8(0x60, end);
        SetBda8(0x61, start);
        var vga = _m.Vga;
        int h = CharHeight;
        int s = start & 0x1F, e = end & 0x1F;

        // Emulación de cursor CGA: valores pensados para celdas de 8 líneas se escalan a la altura real.
        if ((Bda8(0x87) & 0x01) == 0 && s < 8 && e < 8 && h > 8 && (start & 0x20) == 0)
        {
            if (e < s) { }                          // cursor partido: se deja tal cual
            else if (s >= 6 && e >= 6) { s = h - 3; e = h - 2; } // subrayado (06 07)
            else if (s == 0) { e = h - 1; }         // bloque completo
            else { s = s * h / 8; e = (e + 1) * h / 8 - 1; }
        }
        vga.Crtc[0x0A] = (byte)((start & 0x60) | s);
        vga.Crtc[0x0B] = (byte)e;
    }

    void SelectPage(int page)
    {
        SetBda8(0x62, (byte)page);
        SetBda16(0x4E, (ushort)(page * PageSize));
        int start = page * PageSize / 2;
        _m.Vga.Crtc[0x0C] = (byte)(start >> 8);
        _m.Vga.Crtc[0x0D] = (byte)start;
        UpdateHardwareCursor();
    }

    void Scroll(bool up, int lines, byte attribute, int top, int left, int bottom, int right, int page)
    {
        bottom = Math.Min(bottom, Rows - 1);
        right = Math.Min(right, Columns - 1);
        if (top > bottom || left > right) return;

        int height = bottom - top + 1;
        if (lines == 0 || lines > height) lines = height;
        if (!IsTextMode(VideoMode))
        {
            ScrollGraphics(up, lines, attribute, top, left, bottom, right);
            return;
        }
        ushort blank = (ushort)(attribute << 8 | 0x20);

        for (int i = 0; i < height; i++)
        {
            int row = up ? top + i : bottom - i;
            int source = up ? row + lines : row - lines;
            bool fromSource = up ? source <= bottom : source >= top;
            for (int col = left; col <= right; col++)
            {
                ushort cell = fromSource ? Mem.Read16(CellAddress(page, source, col)) : blank;
                Mem.Write16(CellAddress(page, row, col), cell);
            }
        }
    }

    void WriteCharacters(byte ch, byte attribute, int count, int page, bool withAttribute)
    {
        if (!IsTextMode(VideoMode))
        {
            // En modo gráfico AH=09h y 0Ah dibujan el carácter con el color de BL
            var (gRow, gCol) = GetCursor(page);
            for (int i = 0; i < count; i++)
            {
                int c = gCol + i;
                DrawChar(gRow + c / Columns, c % Columns, ch, attribute);
            }
            return;
        }
        var (row, col) = GetCursor(page);
        int pos = row * Columns + col;
        int limit = Rows * Columns;
        for (int i = 0; i < count && pos + i < limit; i++)
        {
            uint addr = TextBase + (uint)(page * PageSize) + (uint)((pos + i) * 2);
            Mem.Write8(addr, ch);
            if (withAttribute) Mem.Write8(addr + 1, attribute);
        }
    }

    /// <summary>Salida tipo teletipo (INT 10h AH=0Eh). attribute = -1 conserva el atributo de la celda.</summary>
    void Teletype(byte ch, int page, int attribute)
    {
        bool text = IsTextMode(VideoMode);
        var (row, col) = GetCursor(page);

        switch (ch)
        {
            case 0x07: Beep(); return;
            case 0x08: if (col > 0) col--; break;
            case 0x0A: row++; break;
            case 0x0D: col = 0; break;
            default:
            {
                if (text)
                {
                    uint addr = CellAddress(page, row, col);
                    Mem.Write8(addr, ch);
                    if (attribute >= 0) Mem.Write8(addr + 1, (byte)attribute);
                }
                else
                {
                    DrawChar(row, col, ch, (byte)(attribute >= 0 ? attribute : 0x0F));
                }
                if (++col >= Columns)
                {
                    col = 0;
                    row++;
                }
                break;
            }
        }

        if (row >= Rows)
        {
            row = Rows - 1;
            byte fill = text ? Mem.Read8(CellAddress(page, row, col) + 1) : (byte)0;
            Scroll(up: true, 1, fill, 0, 0, Rows - 1, Columns - 1, page);
        }
        SetCursor(page, row, col);
    }

    void WriteStringFunction()
    {
        int mode = Cpu.AL, page = Cpu.BH & 7, count = Cpu.CX;
        var saved = GetCursor(page);
        SetCursor(page, Cpu.DH, Cpu.DL);
        uint src = Linear(Cpu.ES, Cpu.BP);
        for (int i = 0; i < count; i++)
        {
            byte ch = Mem.Read8(src++);
            int attr = Cpu.BL;
            if ((mode & 2) != 0) attr = Mem.Read8(src++);
            Teletype(ch, page, ch is 7 or 8 or 10 or 13 ? -1 : attr);
        }
        if ((mode & 1) == 0) SetCursor(page, saved.Row, saved.Col);
    }

    /// <summary>INT 10h AH=05h AL=80h-83h (PCjr y Tandy): páginas de 16 KB que ven la CPU (BL) y la pantalla (BH).</summary>
    void TandyPages()
    {
        var classic = _m.Classic!;
        int register = classic.PageRegister;
        if (Cpu.AL is 0x81 or 0x83) register = register & ~0x38 | (Cpu.BL & 7) << 3;
        if (Cpu.AL is 0x82 or 0x83) register = register & ~0x07 | Cpu.BH & 7;
        classic.PageRegister = (byte)register;
        SetBda8(0x8A, (byte)register);
        Cpu.BH = (byte)(register & 7);
        Cpu.BL = (byte)(register >> 3 & 7);
    }

    /// <summary>INT 10h AH=10h en la Tandy: un registro de paleta, el borde o los 16 y el borde.</summary>
    void TandyPalette()
    {
        var classic = _m.Classic!;
        switch (Cpu.AL)
        {
            case 0x00: if (Cpu.BL < 16) classic.Palette[Cpu.BL] = (byte)(Cpu.BH & 0x0F); break;
            case 0x01: classic.Border = (byte)(Cpu.BH & 0x0F); break;
            case 0x02:
            {
                uint p = Linear(Cpu.ES, Cpu.DX);
                for (uint i = 0; i < 16; i++) classic.Palette[i] = (byte)(Mem.Read8(p + i) & 0x0F);
                classic.Border = (byte)(Mem.Read8(p + 16) & 0x0F);
                break;
            }
        }
    }

    void PaletteFunctions()
    {
        var vga = _m.Vga;
        switch (Cpu.AL)
        {
            case 0x00:
                if (Cpu.BL < 0x10) vga.Attribute[Cpu.BL] = Cpu.BH;
                else if (Cpu.BL == 0x11) vga.Attribute[0x11] = Cpu.BH;
                break;
            case 0x01: vga.Attribute[0x11] = Cpu.BH; break;
            case 0x02:
            {
                uint p = Linear(Cpu.ES, Cpu.DX);
                for (int i = 0; i < 16; i++) vga.Attribute[i] = Mem.Read8(p + (uint)i);
                vga.Attribute[0x11] = Mem.Read8(p + 16);
                break;
            }
            case 0x03:
                vga.Attribute[0x10] = (byte)(Cpu.BL == 0 ? vga.Attribute[0x10] & ~0x08 : vga.Attribute[0x10] | 0x08);
                break;
            case 0x07: Cpu.BH = vga.Attribute[Cpu.BL & 0x1F]; break;
            case 0x08: Cpu.BH = vga.Attribute[0x11]; break;
            case 0x09:
            {
                uint p = Linear(Cpu.ES, Cpu.DX);
                for (int i = 0; i < 16; i++) Mem.Write8(p + (uint)i, vga.Attribute[i]);
                Mem.Write8(p + 16, vga.Attribute[0x11]);
                break;
            }
            case 0x10:
            {
                int i = Cpu.BX & 0xFF;
                vga.Dac[i * 3] = (byte)(Cpu.DH & 0x3F);
                vga.Dac[i * 3 + 1] = (byte)(Cpu.CH & 0x3F);
                vga.Dac[i * 3 + 2] = (byte)(Cpu.CL & 0x3F);
                break;
            }
            case 0x12:
            {
                uint p = Linear(Cpu.ES, Cpu.DX);
                for (int i = 0; i < Cpu.CX; i++)
                    for (int c = 0; c < 3; c++)
                        vga.Dac[((Cpu.BX + i) & 0xFF) * 3 + c] = (byte)(Mem.Read8(p++) & 0x3F);
                break;
            }
            case 0x15:
            {
                int i = Cpu.BX & 0xFF;
                Cpu.DH = vga.Dac[i * 3];
                Cpu.CH = vga.Dac[i * 3 + 1];
                Cpu.CL = vga.Dac[i * 3 + 2];
                break;
            }
            case 0x17:
            {
                uint p = Linear(Cpu.ES, Cpu.DX);
                for (int i = 0; i < Cpu.CX; i++)
                    for (int c = 0; c < 3; c++)
                        Mem.Write8(p++, vga.Dac[((Cpu.BX + i) & 0xFF) * 3 + c]);
                break;
            }
            case 0x18: vga.PelMask = Cpu.BL; break;
            case 0x19: Cpu.BL = vga.PelMask; break;
            case 0x1A: Cpu.BX = 0; break;
        }
        vga.MarkDirty();
    }

    void FontFunctions()
    {
        var vga = _m.Vga;
        byte al = Cpu.AL;
        int block = Cpu.BL & 7;
        switch (al)
        {
            case 0x00:
            case 0x10:
            {
                int height = Cpu.BH == 0 ? 16 : Cpu.BH;
                int count = Cpu.CX;
                var data = new byte[count * height];
                uint src = Linear(Cpu.ES, Cpu.BP);
                for (int i = 0; i < data.Length; i++) data[i] = Mem.Read8(src + (uint)i);
                vga.LoadFont(block, Cpu.DX & 0xFF, count, height, data);
                if (al == 0x10) SetCharHeight(height);
                break;
            }
            case 0x01: case 0x11: vga.LoadFont(block, 0, 256, 14, _fonts.Font8x14); if (al == 0x11) SetCharHeight(14); break;
            case 0x02: case 0x12: vga.LoadFont(block, 0, 256, 8, _fonts.Font8x8); if (al == 0x12) SetCharHeight(8); break;
            case 0x04: case 0x14: vga.LoadFont(block, 0, 256, 16, _fonts.Font8x16); if (al == 0x14) SetCharHeight(16); break;
            case 0x03: vga.Sequencer[0x03] = Cpu.BL; vga.MarkDirty(); break;
            case 0x20: SetVector(0x1F, Cpu.ES, Cpu.BP); break;
            case 0x21: SetVector(0x43, Cpu.ES, Cpu.BP); break;
            case 0x22: SetVector(0x43, RomSeg, Font14Offset); break;
            case 0x23: SetVector(0x43, RomSeg, Font8Offset); break;
            case 0x24: SetVector(0x43, RomSeg, Font16Offset); break;
            case 0x30:
            {
                (ushort seg, ushort off) = Cpu.BH switch
                {
                    0 => (Mem.Read16(0x1F * 4 + 2), Mem.Read16(0x1F * 4)),
                    1 => (Mem.Read16(0x43 * 4 + 2), Mem.Read16(0x43 * 4)),
                    2 or 5 => (RomSeg, Font14Offset),
                    3 => (RomSeg, Font8Offset),
                    4 => (RomSeg, (ushort)(Font8Offset + 1024)),
                    _ => (RomSeg, Font16Offset),
                };
                Cpu.ES = seg;
                Cpu.BP = off;
                Cpu.CX = (ushort)CharHeight;
                Cpu.DL = (byte)(Rows - 1);
                break;
            }
        }
    }

    /// <summary>Cambia la altura de carácter y recalcula filas (400 líneas visibles), como hace la VGA tras AX=111xh.</summary>
    void SetCharHeight(int height)
    {
        var vga = _m.Vga;
        vga.Crtc[0x09] = (byte)((vga.Crtc[0x09] & 0xE0) | (height - 1));
        int rows = 400 / height;
        SetBda8(0x85, (byte)height);
        SetBda8(0x84, (byte)(rows - 1));
        SetBda16(0x4C, (ushort)((rows * Columns * 2 + 0xFF) & ~0xFF));
        vga.Crtc[0x0A] = (byte)(height - 3);
        vga.Crtc[0x0B] = (byte)(height - 2);
        vga.MarkDirty();
    }

    void AlternateSelect()
    {
        switch (Cpu.BL)
        {
            case 0x10: // información de EGA/VGA
                Cpu.BH = 0;     // color
                Cpu.BL = 3;     // 256 KB
                Cpu.CH = 0;
                Cpu.CL = 0x09;
                break;
            case 0x30: case 0x31: case 0x32: case 0x33: case 0x34: case 0x35: case 0x36:
                Cpu.AL = 0x12; // función soportada
                break;
        }
    }
}
