using System.Text;
using Emu.Core.Bus;
using Emu.Core.X86;
using Emu.Machine.Video;

namespace Emu.Machine.Bios;

/// <summary>
/// BIOS emulado en C# (HLE). La ROM en F000h contiene stubs mínimos: cada vector apunta a un stub
/// que ejecuta la trampa <c>FE 38 id</c> y vuelve con IRET; el trabajo real lo hace el método C# asociado.
/// Los stubs se colocan en las direcciones canónicas del IBM PC/AT para los programas que saltan a ellas.
/// </summary>
public sealed partial class PcBios
{
    const uint RomBase = 0xF0000;
    const ushort RomSeg = 0xF000;

    // Distribución de la ROM
    const ushort Font16Offset = 0x0000;   // 4096 bytes
    const ushort Font14Offset = 0x1000;   // 3584 bytes
    const ushort Font8Offset = 0x1E00;    // 2048 bytes (los 128 superiores, en 0x2200, para INT 1Fh)
    const ushort VideoFunctionalityTable = 0x2F00; // 16 bytes
    const ushort StubArea = 0x3000;
    const ushort TandyIdOffset = 0xC000; // fin de la zona de stubs
    const ushort FixedDiskTable = 0xE401;
    const ushort ConfigTable = 0xE6F5;
    const ushort DisketteTable = 0xEFC7;
    const ushort VideoParams = 0xF0A4;
    const ushort Font8LowCanonical = 0xFA6E;
    const ushort DummyIret = 0xFF53;

    readonly PcMachine _m;
    readonly FontSet _fonts;
    readonly byte[] _rom = new byte[0x10000];
    readonly List<Action> _callbacks = [];
    int _cursor = StubArea;

    // Entradas que el código C# necesita conocer
    ushort _int16Entry;
    ushort _postEntry;
    ushort _masterIrqStub, _slaveIrqStub;
    readonly Dictionary<byte, ushort> _vectors = new();

    public PcBios(PcMachine machine, FontSet fonts)
    {
        _m = machine;
        _fonts = fonts;
        Mem = new BiosMemory(machine);
        BuildRom();
    }

    Cpu Cpu => _m.Cpu;
    BiosMemory Mem { get; }

    /// <summary>Copia la ROM a F0000h y la firma de BIOS de vídeo a C0000h, ambas de solo lectura.</summary>
    public void Install()
    {
        Mem.Load(RomBase, _rom);
        Mem.SetReadOnly(RomBase, 0x10000, true);
        if (_m.Classic != null) return; // la CGA, la Tandy y la Hercules no llevan ROM de vídeo

        var vgaRom = new byte[0x8000];
        vgaRom[0] = 0x55;
        vgaRom[1] = 0xAA;
        vgaRom[2] = 0x40; // 32 KB
        vgaRom[3] = 0xCB; // RETF: no hay código de inicialización
        Encoding.ASCII.GetBytes("IBM VGA Compatible").CopyTo(vgaRom, 0x1E);
        if (_m.S3 != null) Encoding.ASCII.GetBytes("S3 86C764").CopyTo(vgaRom, 0x40); // lo buscan los controladores S3
        Mem.Load(0xC0000, vgaRom);
        Mem.SetReadOnly(0xC0000, 0x8000, true);
    }

    /// <summary>Punto de entrada de la trampa FE 38: ejecuta el callback correspondiente.</summary>
    public void Dispatch(ushort id)
    {
        if (id < _callbacks.Count) _callbacks[id]();
    }

    #region Construcción de la ROM

    void BuildRom()
    {
        _fonts.Font8x16.CopyTo(_rom, Font16Offset);
        _fonts.Font8x14.CopyTo(_rom, Font14Offset);
        _fonts.Font8x8.CopyTo(_rom, Font8Offset);
        _fonts.Font8x8.AsSpan(0, 1024).CopyTo(_rom.AsSpan(Font8LowCanonical));

        // Tabla de funcionalidad estática de la VGA (INT 10h AH=1Bh): modos 0-7, 0Dh-0Fh y 10h-13h;
        // 200/350/400 líneas; 8 bloques de fuente (2 activos); funciones varias y punteros de guardado
        byte[] functionality = [0xFF, 0xE0, 0x0F, 0, 0, 0, 0, 0x07, 0x08, 0x02, 0xFF, 0x0E, 0, 0, 0x3F, 0];
        functionality.CopyTo(_rom, VideoFunctionalityTable);

        // Tabla de parámetros de disquete (1,44 MB)
        byte[] dpt = [0xDF, 0x02, 0x25, 0x02, 0x12, 0x1B, 0xFF, 0x54, 0xF6, 0x0F, 0x08];
        dpt.CopyTo(_rom, DisketteTable);
        BuildFixedDiskTable();

        // Tabla de configuración (INT 15h AH=C0h): tamaño 8, modelo, submodelo, revisión y rasgos
        // (bit 6: PIC esclavo, bit 5: RTC, bit 4: INT 15h AH=4Fh en INT 09h)
        bool at = _m.Cpu.Model >= CpuModel.I80286;
        byte[] config = [0x08, 0x00, at ? (byte)0xFC : (byte)0xFE, at ? (byte)0x01 : (byte)0x00, 0x00, 0x70, 0x00, 0x00, 0x00, 0x00];
        config.CopyTo(_rom, ConfigTable);

        _rom[DummyIret] = 0xCF;

        // POST y vector de reset
        ushort postCallback = Register(Post);
        ushort int19 = Register(Int19);
        ushort int18 = Register(Int18);
        _postEntry = 0xE05B;
        Put(_postEntry,
            [.. Trap(postCallback),
             0xCD, 0x19,        // int 19h
             0xCD, 0x18,        // int 18h (si INT 19h vuelve)
             0xF4,              // hlt
             0xEB, 0xFD]);      // jmp hlt
        Put(0xFFF0, [0xEA, 0x5B, 0xE0, 0x00, 0xF0]); // jmp F000:E05B
        Encoding.ASCII.GetBytes("11/22/26").CopyTo(_rom, 0xFFF5);
        _rom[0xFFFE] = _m.Cpu.Model >= CpuModel.I80286 ? (byte)0xFC : (byte)0xFE; // AT / XT

        if (Adapter == Emu.Core.VideoAdapter.Tandy)
        {
            // Los juegos reconocen la Tandy 1000 por estos dos bytes (y entonces usan su vídeo y su sonido)
            _rom[0xFFFE] = 0xFF;
            _rom[ConfigTable + 2] = 0xFF;
            _rom[TandyIdOffset] = 0x21;
        }

        _vectors[0x19] = Canonical(0xE6F2, Stub(int19));
        _vectors[0x18] = Canonical(0xF600, Emit([.. Trap(int18), 0xFB, 0xF4, 0xEB, 0xFD])); // sti; hlt; jmp hlt

        // INT 10h: tras el servicio, si se pidió desde V86 y cambió registros de la VGA, la ROM los vuelve a escribir
        // con OUT de verdad. Así los ve el controlador de vídeo virtual de Windows 386 (*vddvga), que lleva la cuenta
        // del estado de la VGA de cada máquina virtual atrapando los puertos, igual que con un BIOS real.
        ushort replayPending = Register(VgaReplayPending), replayNext = Register(VgaReplayNext);
        _vectors[0x10] = Canonical(0xF065, Emit(
        [
            .. Trap(Register(Int10)),
            .. Trap(replayPending), // ZF=1 si no hay nada que reescribir
            0x75, 0x01,             // jnz reescribir
            0xCF,                   // iret
            0x50, 0x52,             // reescribir: push ax; push dx
            .. Trap(replayNext),    // bucle: DX=puerto, AL=valor, CF=1 si es lectura; ZF=1 al acabar
            0x74, 0x08,             // jz fin
            0x72, 0x03,             // jc leer
            0xEE,                   // out dx,al
            0xEB, 0xF5,             // jmp bucle
            0xEC,                   // leer: in al,dx
            0xEB, 0xF2,             // jmp bucle
            0x5A, 0x58,             // fin: pop dx; pop ax
            0xCF,                   // iret
        ]));
        _vectors[0x11] = Canonical(0xF84D, Stub(Register(Int11)));
        _vectors[0x12] = Canonical(0xF841, Stub(Register(Int12)));
        _vectors[0x13] = Canonical(0xE3FE, Stub(Register(Int13)));
        _vectors[0x14] = Canonical(0xE739, Stub(Register(Int14)));
        // INT 15h AH=86h (espera de CX:DX µs): bucle en la ROM con interrupciones activas, como el BIOS real,
        // para que los temporizadores y la música sigan sonando mientras se espera
        ushort waitStart = Register(WaitStart), waitPoll = Register(WaitPoll);
        ushort int15 = Register(Int15);
        _vectors[0x15] = Canonical(0xF859, Emit(
        [
            0x80, 0xFC, 0x86,       // cmp ah,86h
            0x74, 0x1D,             // je espera
            0x80, 0xFC, 0xC2,       // cmp ah,C2h
            0x74, 0x05,             // je ratón
            .. Trap(int15),
            0xCF,                   // iret
            // ratón PS/2: tras el servicio, IRQ12 (y la cascada) desenmascaradas con OUT reales, para que el PIC
            // virtual de Windows 386 (VPICD) se entere y le haga llegar las interrupciones a la máquina virtual
            .. Trap(int15),
            0x50,                   // push ax
            0xE4, 0xA1,             // in al,A1h
            0x24, 0xEF,             // and al,EFh
            0xE6, 0xA1,             // out A1h,al
            0xE4, 0x21,             // in al,21h
            0x24, 0xFB,             // and al,FBh
            0xE6, 0x21,             // out 21h,al
            0x58,                   // pop ax
            0xCF,                   // iret
            0xFB,                   // espera: sti
            .. Trap(waitStart),     // fija el plazo (o CF=1 si ya hay otra espera en curso: ZF=1 y sale)
            .. Trap(waitPoll),      // bucle: ZF=1 cuando se ha cumplido el plazo
            0x75, 0xFA,             // jnz bucle
            0xCF,                   // iret
        ]));
        _int16Entry = Stub(Register(Int16), sti: true);
        _vectors[0x16] = Canonical(0xE82E, _int16Entry);
        _vectors[0x17] = Canonical(0xEFD2, Stub(Register(Int17)));
        _vectors[0x1A] = Canonical(0xFE6E, Stub(Register(Int1A)));
        _vectors[0x05] = DummyIret; // Impr Pant: sin impresora

        // IRQ0: tic del reloj → INT 1Ch → EOI
        _vectors[0x08] = Canonical(0xFEA5, Emit(
        [
            .. Trap(Register(Int08)),
            0xCD, 0x1C,             // int 1Ch
            0x50,                   // push ax
            0xB0, 0x20,             // mov al,20h
            0xE6, 0x20,             // out 20h,al
            0x58,                   // pop ax
            0xCF,                   // iret
        ]));

        // IRQ1: teclado. Lee el scancode, deja que INT 15h AH=4Fh lo intercepte y lo procesa.
        _vectors[0x09] = Canonical(0xE987, Emit(
        [
            0x50,                   // push ax
            0xE4, 0x60,             // in al,60h
            0xB4, 0x4F,             // mov ah,4Fh
            0xF9,                   // stc
            0xCD, 0x15,             // int 15h
            0x73, 0x04,             // jnc fin (scancode consumido)
            .. Trap(Register(Int09)),
            0xB0, 0x20,             // fin: mov al,20h
            0xE6, 0x20,             // out 20h,al
            0x58,                   // pop ax
            0xCF,                   // iret
        ]));

        BuildNetworkHook();
        BuildCdRom();
        BuildMouse();
        BuildVesa();
        BuildIpx();

        // IRQ sin manejador: solo EOI
        _masterIrqStub = Emit([0x50, 0xB0, 0x20, 0xE6, 0x20, 0x58, 0xCF]);
        _slaveIrqStub = Emit([0x50, 0xB0, 0x20, 0xE6, 0xA0, 0xE6, 0x20, 0x58, 0xCF]);
    }

    void BuildFixedDiskTable()
    {
        var g = _m.HardDisk.Geometry;
        if (g.Heads == 0) return;
        var t = _rom.AsSpan(FixedDiskTable, 16);
        t[0] = (byte)g.Cylinders;
        t[1] = (byte)(g.Cylinders >> 8);
        t[2] = (byte)g.Heads;
        t[5] = t[6] = 0xFF;                 // sin precompensación
        t[8] = (byte)(g.Heads > 8 ? 0x08 : 0);
        t[12] = t[0];
        t[13] = t[1];
        t[14] = (byte)g.SectorsPerTrack;
    }

    ushort Register(Action handler)
    {
        _callbacks.Add(handler);
        return (ushort)(_callbacks.Count - 1);
    }

    static byte[] Trap(ushort id) => [0xFE, 0x38, (byte)id, (byte)(id >> 8)];

    ushort Emit(byte[] code)
    {
        ushort at = (ushort)_cursor;
        code.CopyTo(_rom, _cursor);
        _cursor += code.Length;
        if (_cursor > TandyIdOffset) throw new InvalidOperationException("La zona de stubs de la ROM está llena.");
        return at;
    }

    void Put(ushort offset, byte[] code) => code.CopyTo(_rom, offset);

    /// <summary>Stub estándar: [STI] + trampa + IRET.</summary>
    ushort Stub(ushort callbackId, bool sti = false) =>
        Emit(sti ? [0xFB, .. Trap(callbackId), 0xCF] : [.. Trap(callbackId), 0xCF]);

    /// <summary>Pone un JMP en la dirección canónica hacia el stub y devuelve la dirección canónica.</summary>
    ushort Canonical(ushort canonical, ushort target)
    {
        int rel = target - (canonical + 3);
        Put(canonical, [0xE9, (byte)rel, (byte)(rel >> 8)]);
        return canonical;
    }

    #endregion

    #region Utilidades

    byte Bda8(int offset) => Mem.Read8(0x400u + (uint)offset);
    void SetBda8(int offset, byte value) => Mem.Write8(0x400u + (uint)offset, value);
    ushort Bda16(int offset) => Mem.Read16(0x400u + (uint)offset);
    void SetBda16(int offset, ushort value) => Mem.Write16(0x400u + (uint)offset, value);

    void SetVector(int vector, ushort segment, ushort offset)
    {
        Mem.Write16((uint)vector * 4, offset);
        Mem.Write16((uint)vector * 4 + 2, segment);
    }

    static uint Linear(ushort segment, ushort offset) => ((uint)segment << 4) + offset;

    /// <summary>Modifica un flag en la copia de FLAGS apilada por INT, para que IRET lo devuelva al llamador.</summary>
    void SetCallerFlag(uint flag, bool value)
    {
        uint addr = Linear(Cpu.SS, (ushort)(Cpu.SP + 4));
        ushort flags = Mem.Read16(addr);
        flags = value ? (ushort)(flags | flag) : (ushort)(flags & ~flag);
        Mem.Write16(addr, flags);
        Cpu.SetFlag(flag, value);
    }

    #endregion

    #region POST y arranque

    void Post()
    {
        // Código de apagado de la CMOS: así vuelven al modo real los programas que salen del modo
        // protegido reiniciando la CPU (286, y algunos extensores en 386).
        byte shutdown = _m.Cmos.Read(0x0F);
        _m.Cmos.Write(0x0F, 0);
        if (shutdown is 0x05 or 0x09 or 0x0A)
        {
            if (shutdown == 0x05)
            {
                _m.Io.Out8(0x20, 0x20);
                _m.Io.Out8(0xA0, 0x20);
            }
            // Salto lejano a la dirección guardada en 40:67 (el programa recupera su pila por su cuenta)
            Cpu.CS = Bda16(0x69);
            Cpu.IP = Bda16(0x67);
            return;
        }

        bool warm = Bda16(0x72) == 0x1234;
        ResetNetwork();
        ResetIpx();
        _m.CdAudio.Stop(); // aquí y no al reiniciar la CPU: los programas en modo protegido la reinician para volver al real
        Mouse.Installed = false; // hasta que un programa vuelva a llamar a INT 33h AX=0
        _handlerSeg = _handlerOff = _handlerMask = 0;
        _handlerBusy = false;
        _waitDeadlines.Clear();
        _vgaReplay.Clear();

        // Vectores: 00h-5Fh a un IRET; el resto a cero salvo las IRQ del esclavo.
        for (int v = 0; v < 0x100; v++)
            SetVector(v, v < 0x60 ? RomSeg : (ushort)0, v < 0x60 ? DummyIret : (ushort)0);
        for (int v = 0x08; v <= 0x0F; v++) SetVector(v, RomSeg, _masterIrqStub);
        for (int v = 0x70; v <= 0x77; v++) SetVector(v, RomSeg, _slaveIrqStub);
        foreach (var (vector, offset) in _vectors) SetVector(vector, RomSeg, offset);
        SetVector(0x1D, RomSeg, VideoParams);
        SetVector(0x1E, RomSeg, DisketteTable);
        SetVector(0x1F, RomSeg, Font8Offset + 1024);
        SetVector(0x41, RomSeg, FixedDiskTable);
        SetVector(0x43, RomSeg, Font8Offset);

        // Área de datos del BIOS
        Mem.Ram.AsSpan(0x400, 0x100).Clear();
        int floppies = 1;
        // Puertos serie y paralelo: sus direcciones en 40:00 y 40:08 (los que no existen no ocupan hueco)
        var serial = _m.SerialPorts.OfType<Emu.Hardware.Serial.Uart16550>().ToList();
        for (int i = 0; i < serial.Count; i++) SetBda16(i * 2, serial[i].BasePort);
        int parallel = _m.Parallel != null ? 1 : 0;
        if (_m.Parallel is { } lpt) SetBda16(0x08, lpt.BasePort);
        for (int i = 0; i < 4; i++) SetBda8(0x7C + i, 1); // tiempo de espera de los puertos serie
        for (int i = 0; i < 3; i++) SetBda8(0x78 + i, 20); // y de las impresoras
        int video = Adapter == Emu.Core.VideoAdapter.Hercules ? 0x30 : 0x20;
        // disquete, coprocesador (486DX), ratón PS/2 (desde el 286: INT 15h C2h), vídeo 80x25 color o mono, nº de puertos
        // serie (bits 9-11), puerto de juegos (bit 12) e impresoras (bits 14-15)
        SetBda16(0x10, (ushort)(0x0001 | (Cpu.HasFpu ? 0x0002 : 0) | (Cpu.Model >= CpuModel.I80286 ? 0x0004 : 0) | video | ((floppies - 1) << 6)
                                | serial.Count << 9 | (_m.GamePort != null ? 0x1000 : 0) | parallel << 14));
        SetBda16(0x13, PcMachine.ConventionalMemoryKb);
        _typed.Clear(); // lo que quedara por teclear no sobrevive al reinicio
        SetBda16(0x1A, 0x1E);
        SetBda16(0x1C, 0x1E);
        SetBda16(0x80, 0x1E);
        SetBda16(0x82, 0x3E);
        SetBda8(0x75, (byte)(_m.HardDisk.Media != null ? 1 : 0));
        SetBda8(0x96, 0x10); // teclado ampliado de 101/102 teclas
        if (warm) SetBda16(0x72, 0x1234);

        // Controladores de interrupciones: maestro en 08h, esclavo en 70h
        var io = _m.Io;
        io.Out8(0x20, 0x11); io.Out8(0x21, 0x08); io.Out8(0x21, 0x04); io.Out8(0x21, 0x01);
        io.Out8(0xA0, 0x11); io.Out8(0xA1, 0x70); io.Out8(0xA1, 0x02); io.Out8(0xA1, 0x01);
        io.Out8(0x21, 0xB8); // activas IRQ0, 1, 2 (cascada) y 6
        io.Out8(0xA1, 0xFF);

        _m.Pit.InitializeLikeBios();
        SetTicksFromRtc();
        SetVideoMode(0x03);

        string cpu = Cpu.Model switch
        {
            CpuModel.I8086 => "8086",
            CpuModel.I80186 => "80186",
            CpuModel.I80286 => "80286",
            CpuModel.I80386 => "80386",
            _ => "80486",
        };
        WriteString($"{Emu.Core.AppInfo.Name} BIOS - CPU {cpu} - {PcMachine.ConventionalMemoryKb} KB\r\n");
        if (_m.FloppyA.Media != null) WriteString($"A: {_m.FloppyA.Media.Name}\r\n");
        if (_m.HardDisk.Media != null)
        {
            var g = _m.HardDisk.Geometry;
            WriteString($"C: {_m.HardDisk.Media.Name} ({g.Cylinders}/{g.Heads}/{g.SectorsPerTrack}, {g.TotalSectors / 2048} MB)\r\n");
        }
        WriteString("\r\n");

        // Pila del BIOS; el stub de POST continúa con INT 19h
        Cpu.SS = 0x0030;
        Cpu.SP = 0x0100;
        Cpu.SetFlag(Cpu.IF, true);
    }

    /// <summary>
    /// Arranque como un BIOS de la época: primero A: si hay disquete, después C:. Carga el sector de
    /// arranque en 0000:7C00 y salta a él con DL = unidad. Si ninguno sirve, vuelve al stub (INT 18h).
    /// </summary>
    void Int19()
    {
        var sector = new byte[512];
        DiskDrive? drive = null;
        foreach (var candidate in new[] { _m.FloppyA, _m.HardDisk })
        {
            if (candidate.Media == null) continue;
            candidate.Media.Read(0, sector);
            bool bootable = candidate.IsFloppy
                ? sector[0] is 0xEB or 0xE9 || (sector[510] == 0x55 && sector[511] == 0xAA)
                : sector[510] == 0x55 && sector[511] == 0xAA;
            if (bootable) { drive = candidate; break; }
        }
        if (drive is null) return;

        Mem.Load(0x7C00, sector);
        drive.Changed = false;
        Cpu.DX = drive.Number;
        Cpu.ES = 0;
        Cpu.DS = 0;
        Cpu.SS = 0;
        Cpu.SP = 0x7C00;
        Cpu.CS = 0;
        Cpu.IP = 0x7C00;
        Cpu.SetFlag(Cpu.IF, true);
    }

    void Int18()
    {
        WriteString(T("No hay ningún disco de arranque. Revisa la versión en la configuración.\r\n"));
    }

    void WriteString(string text)
    {
        foreach (byte b in Cp437.Encode(text)) Teletype(b, page: Bda8(0x62), attribute: -1);
    }

    #endregion
}

/// <summary>Conversión mínima de texto a la página de códigos 437 para los mensajes del BIOS.</summary>
static class Cp437
{
    const string Upper = "ÇüéâäàåçêëèïîìÄÅÉæÆôöòûùÿÖÜ¢£¥₧ƒáíóúñÑªº¿⌐¬½¼¡«»";

    public static byte[] Encode(string text)
    {
        var result = new byte[text.Length];
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            int idx = Upper.IndexOf(c);
            result[i] = c < 0x80 ? (byte)c : idx >= 0 ? (byte)(0x80 + idx) : (byte)'?';
        }
        return result;
    }
}
