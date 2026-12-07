using Emu.Core;
using Emu.Core.X86;
using Emu.Hardware;
using Emu.Machine;
using Emu.Machine.Video;

namespace Emu.Tests;

/// <summary>Fase 6: memoria planar de la VGA, INT 10h en modo gráfico y renderizado por registros.</summary>
public class GraphicsTests
{
    #region VGA a nivel de registros

    static VgaDevice PlanarVga()
    {
        var vga = new VgaDevice(() => 0);
        vga.Sequencer[2] = 0x0F; // todos los planos
        vga.Sequencer[4] = 0x06; // sin chain-4
        vga.Graphics[6] = 0x05;  // gráficos, A0000h-AFFFFh
        vga.Graphics[8] = 0xFF;  // máscara de bits
        return vga;
    }

    [Fact]
    public void WriteMode0_WithSetReset_WritesColourToAllPlanes()
    {
        var vga = PlanarVga();
        vga.Graphics[0] = 0x0A; // set/reset = 1010b
        vga.Graphics[1] = 0x0F; // habilitado en los cuatro planos
        vga.Write(0xA0010, 0x00);
        Assert.Equal([0x00, 0xFF, 0x00, 0xFF], vga.Planes.Select(p => p[0x10]));
    }

    [Fact]
    public void WriteMode0_BitMask_KeepsLatchedPixels()
    {
        var vga = PlanarVga();
        for (int p = 0; p < 4; p++) vga.Planes[p][0x20] = 0xF0;
        vga.Read(0xA0020);          // carga los latches
        vga.Graphics[8] = 0x0F;     // solo los 4 bits bajos
        vga.Write(0xA0020, 0xFF);
        Assert.All(vga.Planes, p => Assert.Equal(0xFF, p[0x20]));

        vga.Read(0xA0020);          // latches = FFh
        vga.Graphics[8] = 0x81;
        vga.Write(0xA0020, 0x00);
        Assert.All(vga.Planes, p => Assert.Equal(0x7E, p[0x20]));
    }

    [Fact]
    public void WriteMode1_CopiesLatches()
    {
        var vga = PlanarVga();
        byte[] src = [0x11, 0x22, 0x33, 0x44];
        for (int p = 0; p < 4; p++) vga.Planes[p][0x100] = src[p];
        vga.Graphics[5] = 0x01;
        vga.Read(0xA0100);
        vga.Write(0xA0200, 0x00);
        Assert.Equal(src, vga.Planes.Select(p => p[0x200]));
    }

    [Fact]
    public void WriteMode2_ExpandsColourByBitMask()
    {
        var vga = PlanarVga();
        vga.Graphics[5] = 0x02;
        vga.Graphics[8] = 0x80; // píxel de la izquierda
        vga.Write(0xA0000, 0x0C); // color 12 = planos 2 y 3
        Assert.Equal([0x00, 0x00, 0x80, 0x80], vga.Planes.Select(p => p[0]));
    }

    [Fact]
    public void MapMask_LimitsPlanesWritten()
    {
        var vga = PlanarVga();
        vga.Sequencer[2] = 0x04;
        vga.Write(0xA0005, 0x5A);
        Assert.Equal([0x00, 0x00, 0x5A, 0x00], vga.Planes.Select(p => p[5]));
    }

    [Fact]
    public void ReadMode0_ReturnsSelectedPlane_ReadMode1_ComparesColour()
    {
        var vga = PlanarVga();
        vga.Planes[0][7] = 0b1100_0000;
        vga.Planes[1][7] = 0b1010_0000;
        vga.Graphics[4] = 1;
        Assert.Equal(0b1010_0000, vga.Read(0xA0007));

        vga.Graphics[5] = 0x08;  // modo de lectura 1
        vga.Graphics[2] = 0x03;  // buscar el color 3
        vga.Graphics[7] = 0x0F;
        Assert.Equal(0b1000_0000, vga.Read(0xA0007)); // solo el primer píxel tiene los planos 0 y 1 a uno (y 2, 3 a cero)
    }

    [Fact]
    public void Chain4_SpreadsConsecutiveBytesAcrossPlanes()
    {
        var vga = PlanarVga();
        vga.Sequencer[4] = 0x0E;
        vga.Graphics[5] = 0x40;
        for (uint i = 0; i < 8; i++) vga.Write(0xA0000 + i, (byte)(i + 1));
        Assert.Equal(1, vga.Planes[0][0]);
        Assert.Equal(4, vga.Planes[3][0]);
        Assert.Equal(5, vga.Planes[0][1]);
        for (uint i = 0; i < 8; i++) Assert.Equal(i + 1, vga.Read(0xA0000 + i));
    }

    #endregion

    #region INT 10h y renderizado

    /// <summary>Máquina sin discos con un programa cargado en 1000:0000, ejecutado hasta su HLT final.</summary>
    static PcMachine RunProgram(params byte[] code) => RunProgram(VideoAdapter.Svga, code);

    static PcMachine RunProgram(VideoAdapter adapter, params byte[] code)
    {
        var m = new PcMachine(new MachineOptions { Cpu = CpuModel.I80386, CyclesPerMs = 5_000, Fonts = BlockFont(), Video = adapter });
        m.Run(m.Scheduler.MsToTicks(300)); // POST

        for (int i = 0; i < code.Length; i++) m.Memory.Write8(0x10000u + (uint)i, code[i]);
        m.Memory.Write8(0x10000u + (uint)code.Length, 0xFA);     // CLI
        m.Memory.Write8(0x10000u + (uint)code.Length + 1, 0xF4); // HLT
        var cpu = m.Cpu;
        cpu.LoadSegment(SegmentRegister.CS, 0x1000);
        cpu.LoadSegment(SegmentRegister.DS, 0x0000);
        cpu.LoadSegment(SegmentRegister.ES, 0x0000);
        cpu.LoadSegment(SegmentRegister.SS, 0x0000);
        cpu.ESP = 0x7000;
        cpu.EIP = 0;
        cpu.Halted = false;
        cpu.SetFlag(Cpu.IF, true);

        for (int i = 0; i < 100 && !(cpu.Halted && !cpu.InterruptsEnabled); i++) m.Run(m.Scheduler.MsToTicks(10));
        Assert.True(cpu.Halted && !cpu.InterruptsEnabled, "El programa no terminó");
        return m;
    }

    /// <summary>Fuente vacía salvo el carácter DBh (bloque sólido) en las tres alturas.</summary>
    static FontSet BlockFont()
    {
        byte[] f16 = new byte[4096], f14 = new byte[3584], f8 = new byte[2048];
        Array.Fill(f16, (byte)0xFF, 0xDB * 16, 16);
        Array.Fill(f14, (byte)0xFF, 0xDB * 14, 14);
        Array.Fill(f8, (byte)0xFF, 0xDB * 8, 8);
        return new FontSet(f16, f14, f8, "prueba");
    }

    static ScreenRenderer Render(PcMachine m)
    {
        var r = new ScreenRenderer();
        r.Render(m, blinkOn: true, cursorOn: false);
        return r;
    }

    static uint Pixel(ScreenRenderer r, int x, int y) => r.Pixels[y * r.Width + x];

    [Theory]
    [InlineData(VideoAdapter.Svga, 0x1A, 0x03, 0x4F, 0x13)]
    [InlineData(VideoAdapter.Vga, 0x1A, 0x03, 0x00, 0x13)]
    [InlineData(VideoAdapter.Ega, 0x00, 0x03, 0x00, 0x03)] // sin AH=1Ah ni modo 13h
    [InlineData(VideoAdapter.Cga, 0x00, 0x10, 0x00, 0x03)] // AH=12h BL=10h sin respuesta: "no hay EGA"
    public void VideoAdapter_IsReportedByBiosAsTheRealCard(VideoAdapter adapter, int vgaCheck, int egaMemory, int vesa, int modeAfter13h)
    {
        using var m = RunProgram(adapter,
            0xB8, 0x00, 0x1A, 0xCD, 0x10, 0xA2, 0x00, 0x06,        // AX=1A00h: combinación de pantallas → [600h]=AL
            0xB4, 0x12, 0xB3, 0x10, 0xCD, 0x10, 0x88, 0x1E, 0x01, 0x06, // AH=12h BL=10h: información EGA → [601h]=BL
            0xB8, 0x00, 0x4F, 0xBF, 0x00, 0x08, 0xCD, 0x10, 0xA2, 0x02, 0x06, // AX=4F00h: VESA → [602h]=AL
            0xB8, 0x13, 0x00, 0xCD, 0x10, 0xB4, 0x0F, 0xCD, 0x10, 0xA2, 0x03, 0x06); // modo 13h y AH=0Fh → [603h]=modo
        Assert.Equal(vgaCheck, m.Memory.Read8(0x600));
        Assert.Equal(egaMemory, m.Memory.Read8(0x601));
        Assert.Equal(vesa, m.Memory.Read8(0x602));
        Assert.Equal(modeAfter13h, m.Memory.Read8(0x603));
    }

    [Theory]
    [InlineData(VideoAdapter.Cga, 8, 200)]
    [InlineData(VideoAdapter.Ega, 14, 350)]
    [InlineData(VideoAdapter.Vga, 16, 400)]
    public void VideoAdapter_TextModeHasTheCardsCellsAndLines(VideoAdapter adapter, int charHeight, int lines)
    {
        using var m = RunProgram(adapter,
            0xB8, 0x03, 0x00, 0xCD, 0x10,  // modo 3
            0xB8, 0xDB, 0x0E, 0xCD, 0x10); // AH=0Eh: bloque sólido en (0,0)
        var r = Render(m);
        int cell = adapter == VideoAdapter.Vga ? 9 : 8;
        Assert.Equal((80 * cell, lines), (r.Width, r.Height));
        Assert.NotEqual(Pixel(r, 0, 1), Pixel(r, 0, charHeight)); // el bloque ocupa justo una celda de alto
        Assert.Equal(Pixel(r, 0, 1), Pixel(r, 7, charHeight - 1));
        Assert.NotEqual(Pixel(r, 0, 1), Pixel(r, cell, 1));
    }

    [Fact]
    public void Mode13h_PixelsFromBiosAndDirectWrites()
    {
        using var m = RunProgram(
            0xB8, 0x13, 0x00, 0xCD, 0x10,                   // mov ax,13h / int 10h
            0xB8, 0x05, 0x0C, 0xB7, 0x00,                   // mov ax,0C05h / mov bh,0
            0xB9, 0x0A, 0x00, 0xBA, 0x14, 0x00, 0xCD, 0x10, // cx=10, dx=20, int 10h
            0xB8, 0x00, 0xA0, 0x8E, 0xC0,                   // mov ax,A000h / mov es,ax
            0x26, 0xC6, 0x06, 0x0B, 0x19, 0x09,             // mov byte es:[20*320+11], 9
            0xB4, 0x0D, 0xB9, 0x0B, 0x00, 0xBA, 0x14, 0x00, 0xCD, 0x10, // int 10h AH=0Dh (11,20)
            0xA2, 0x00, 0x06);                              // mov [0600h],al

        Assert.Equal(0x13, m.Memory.Read8(0x449));
        Assert.Equal(9, m.Memory.Read8(0x600));
        Assert.Equal(5, m.Memory.Read8(0xA0000 + 20 * 320 + 10));

        var r = Render(m);
        Assert.Equal((320, 200), (r.Width, r.Height));
        Assert.Equal(0xFFAA00AAu, Pixel(r, 10, 20)); // magenta
        Assert.Equal(0xFF5555FFu, Pixel(r, 11, 20)); // azul claro
        Assert.Equal(0xFF000000u, Pixel(r, 12, 20));
    }

    [Fact]
    public void Mode12h_PutPixelAndTeletypeText()
    {
        using var m = RunProgram(
            0xB8, 0x12, 0x00, 0xCD, 0x10,                   // modo 12h
            0xB8, 0x0E, 0x0C, 0xB7, 0x00,                   // color 14
            0xB9, 0x64, 0x01, 0xBA, 0xC8, 0x01, 0xCD, 0x10, // (356,456)
            0xB4, 0x0D, 0xCD, 0x10, 0xA2, 0x00, 0x06,       // leer el píxel
            0xB8, 0xDB, 0x0E, 0xB3, 0x0C, 0xCD, 0x10);      // AH=0Eh '█' en rojo claro

        Assert.Equal(14, m.Memory.Read8(0x600));
        var r = Render(m);
        Assert.Equal((640, 480), (r.Width, r.Height));
        Assert.Equal(0xFFFFFF55u, Pixel(r, 356, 456)); // amarillo
        Assert.Equal(0xFFFF5555u, Pixel(r, 0, 0));     // bloque sólido de la fuente
        Assert.Equal(0xFF000000u, Pixel(r, 8, 0));
    }

    [Fact]
    public void Mode4_CgaInterleavedMemory()
    {
        using var m = RunProgram(
            0xB8, 0x04, 0x00, 0xCD, 0x10,                   // modo 4
            0xB8, 0x03, 0x0C, 0xB7, 0x00,                   // color 3
            0xB9, 0x00, 0x00, 0xBA, 0x01, 0x00, 0xCD, 0x10); // (0,1): línea impar → BA000h

        Assert.Equal(0xC0, m.Memory.Read8(0xBA000));
        var r = Render(m);
        Assert.Equal((320, 200), (r.Width, r.Height));
        Assert.Equal(0xFFFFFFFFu, Pixel(r, 0, 1)); // paleta 1 intensa: blanco
        Assert.Equal(0xFF000000u, Pixel(r, 1, 1));
        Assert.Equal(0xFF000000u, Pixel(r, 0, 0));
    }

    [Fact]
    public void ReturningToTextMode_RestoresFontAndScreen()
    {
        using var m = RunProgram(
            0xB8, 0x13, 0x00, 0xCD, 0x10,
            0xB8, 0x03, 0x00, 0xCD, 0x10,
            0xB8, 0x41, 0x0E, 0xCD, 0x10);                  // 'A'
        Assert.StartsWith("A", ScreenRenderer.GetTextLines(m)[0]);
        var r = Render(m);
        Assert.Equal((720, 400), (r.Width, r.Height));
    }

    [Fact]
    public void ModeX_UnchainedRenderingFollowsRegisters()
    {
        // Mode X a mano: modo 13h, quitar chain-4 y escribir el plano 1 directamente
        using var m = RunProgram(
            0xB8, 0x13, 0x00, 0xCD, 0x10,
            0xBA, 0xC4, 0x03, 0xB8, 0x04, 0x06, 0xEF,       // secuenciador 4 = 06h (sin chain-4)
            0xB8, 0x02, 0x02, 0xEF,                         // máscara de mapa = plano 1
            0xB8, 0x00, 0xA0, 0x8E, 0xC0,
            0x26, 0xC6, 0x06, 0x00, 0x00, 0x0F);            // es:[0] = 15 → píxel (1,0)

        var r = Render(m);
        Assert.Equal(0xFFFFFFFFu, Pixel(r, 1, 0));
        Assert.Equal(0xFF000000u, Pixel(r, 0, 0));
    }

    #endregion

    #region VESA

    [Fact]
    public void Vesa_ReportsInfoAndModes()
    {
        // 4F00h en 0000:2000 y 4F01h (modo 101h) en 0000:2200; AX de cada llamada en 0000:3000/3002
        using var m = RunProgram(
            0xBF, 0x00, 0x20, 0xB8, 0x00, 0x4F, 0xCD, 0x10, // mov di,2000h / mov ax,4F00h / int 10h
            0xA3, 0x00, 0x30,                               // mov [3000h],ax
            0xBF, 0x00, 0x22, 0xB9, 0x01, 0x01,             // mov di,2200h / mov cx,101h
            0xB8, 0x01, 0x4F, 0xCD, 0x10,                   // mov ax,4F01h / int 10h
            0xA3, 0x02, 0x30);                              // mov [3002h],ax
        var mem = m.Memory;
        Assert.Equal(0x004F, mem.Read16(0x3000));
        Assert.Equal(0x004F, mem.Read16(0x3002));
        Assert.Equal("VESA", System.Text.Encoding.ASCII.GetString([mem.Read8(0x2000), mem.Read8(0x2001), mem.Read8(0x2002), mem.Read8(0x2003)]));
        Assert.Equal(0x0102, mem.Read16(0x2004));
        Assert.Equal(32, mem.Read16(0x2012));                // 2 MB en bloques de 64 KB

        // Lista de modos: puntero lejano en +0Eh, terminada en FFFFh
        uint list = (uint)(mem.Read16(0x2010) << 4) + mem.Read16(0x200E);
        var modes = new List<int>();
        for (uint a = list; mem.Read16(a) != 0xFFFF; a += 2) modes.Add(mem.Read16(a));
        Assert.Contains(0x101, modes);

        Assert.Equal(640, mem.Read16(0x2200 + 18));
        Assert.Equal(480, mem.Read16(0x2200 + 20));
        Assert.Equal(8, mem.Read8(0x2200 + 25));             // bits por píxel
        Assert.Equal(0xA000, mem.Read16(0x2200 + 8));        // ventana A
    }

    [Fact]
    public void Vesa_640x480_BankSwitchingAndRendering()
    {
        // Modo 101h; banco 4 (= 256 KB) con 4F05h; es:[0010h] = 2Ah → byte 4×65536+16 → (16 + 262144) píxel
        using var m = RunProgram(
            0xB8, 0x02, 0x4F, 0xBB, 0x01, 0x01, 0xCD, 0x10, // mov ax,4F02h / mov bx,101h / int 10h
            0xB8, 0x05, 0x4F, 0x31, 0xDB, 0xBA, 0x04, 0x00, 0xCD, 0x10, // mov ax,4F05h / xor bx,bx / mov dx,4 / int 10h
            0xB8, 0x00, 0xA0, 0x8E, 0xC0,                   // mov ax,A000h / mov es,ax
            0x26, 0xC6, 0x06, 0x10, 0x00, 0x0F);            // mov byte es:[10h],0Fh (blanco en la paleta por defecto)

        Assert.Equal(0x101, m.Vga.Svga?.Number);
        int offset = 4 * 65536 + 16;
        Assert.Equal(0x0F, m.Vga.SvgaMemory[offset]);
        var r = Render(m);
        Assert.Equal((640, 480), (r.Width, r.Height));
        Assert.Equal(0xFFFFFFFFu, Pixel(r, offset % 640, offset / 640));

        // Volver a un modo estándar quita la SVGA
        TestPrograms.Load(m, 0xB8, 0x03, 0x00, 0xCD, 0x10);
        Assert.True(TestPrograms.RunUntilFinished(m));
        Assert.Null(m.Vga.Svga);
    }

    [Fact]
    public void Vesa_WindowFunctionCanBeCalledDirectly()
    {
        // Juegos que llaman a WinFuncPtr (CALL FAR) en vez de a INT 10h: cambia el banco y vuelve con RETF
        using var m = RunProgram(
            0xBF, 0x00, 0x22, 0xB9, 0x01, 0x01, 0xB8, 0x01, 0x4F, 0xCD, 0x10, // 4F01h → 0000:2200
            0xB8, 0x02, 0x4F, 0xBB, 0x01, 0x01, 0xCD, 0x10,                   // 4F02h 101h
            0x31, 0xDB, 0xBA, 0x03, 0x00,                                     // xor bx,bx / mov dx,3
            0xFF, 0x1E, 0x0C, 0x22);                                          // call far [220Ch]
        Assert.Equal(3, m.Vga.SvgaBank);
    }

    #endregion

    [Fact]
    public void TextColors_ReplaceOnlyDosBlackAndGray()
    {
        using var m = RunProgram(0x90);                       // modo 3 tras el POST
        // Bloque gris sobre negro, espacio gris sobre negro, bloque blanco brillante, bloque gris sobre azul
        byte[] cells = [0xDB, 0x07, 0x20, 0x07, 0xDB, 0x0F, 0x20, 0x17];
        for (int i = 0; i < cells.Length; i++) m.Memory.Write8(0xB8000u + (uint)i, cells[i]);
        var r = new ScreenRenderer { TextBackground = 0xFF001400, TextForeground = 0xFF33FF66 };
        r.Render(m, blinkOn: true, cursorOn: false);
        int cell = r.Width / 80;
        Assert.Equal(0xFF33FF66u, Pixel(r, 2, 2));              // texto gris → verde
        Assert.Equal(0xFF001400u, Pixel(r, cell + 2, 2));       // fondo negro → verde oscuro
        Assert.Equal(0xFFFFFFFFu, Pixel(r, cell * 2 + 2, 2));   // el blanco brillante no cambia
        Assert.Equal(0xFF0000AAu, Pixel(r, cell * 3 + 2, 2));   // ni el fondo azul

        var original = Render(m);
        Assert.Equal(0xFFAAAAAAu, Pixel(original, 2, 2));
        Assert.Equal(0xFF000000u, Pixel(original, cell + 2, 2));
    }
}
