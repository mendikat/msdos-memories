using System.Text;
using Emu.Core;
using Emu.Core.X86;
using Emu.Machine;
using Emu.Machine.Video;
using static Emu.Tests.TestPrograms;

namespace Emu.Tests;

/// <summary>S3 Trio64: identificación, VBE 2.0 con búfer lineal, acelerador 2D y cursor por hardware.</summary>
public class S3Tests
{
    static PcMachine NewS3Machine()
    {
        var m = new PcMachine(new MachineOptions { Cpu = CpuModel.I80386, CyclesPerMs = 5_000, Video = VideoAdapter.S3Trio64 });
        m.Run(m.Scheduler.MsToTicks(300));
        return m;
    }

    static void Crtc(PcMachine m, int index, int value)
    {
        m.Io.Out8(0x3D4, (byte)index);
        m.Io.Out8(0x3D5, (byte)value);
    }

    static int ReadCrtc(PcMachine m, int index)
    {
        m.Io.Out8(0x3D4, (byte)index);
        return m.Io.In8(0x3D5);
    }

    static void Unlock(PcMachine m)
    {
        Crtc(m, 0x38, 0x48);
        Crtc(m, 0x39, 0xA5);
    }

    /// <summary>INT 10h AX=4F02h con el modo dado.</summary>
    static void SetMode(PcMachine m, int mode)
    {
        Load(m, 0xB8, 0x02, 0x4F, 0xBB, (byte)mode, (byte)(mode >> 8), 0xCD, 0x10, 0xA3, 0x00, 0x06);
        Assert.True(RunUntilFinished(m));
        Assert.Equal(0x004F, m.Memory.Read16(0x600));
    }

    [Fact]
    public void Identification_ChipIdAndLockedRegisters()
    {
        using var m = NewS3Machine();
        Assert.Equal("S3 86C764", Encoding.ASCII.GetString(Enumerable.Range(0, 9).Select(i => m.Memory.Read8(0xC0040 + (uint)i)).ToArray()));
        Assert.Equal((0xE1, 0x88, 0x11), (ReadCrtc(m, 0x30), ReadCrtc(m, 0x2D), ReadCrtc(m, 0x2E)));

        Crtc(m, 0x38, 0x00);
        Crtc(m, 0x35, 0x05);
        Assert.Equal(0, ReadCrtc(m, 0x35)); // bloqueado: no cambia
        Unlock(m);
        Crtc(m, 0x35, 0x05);
        Assert.Equal(5, ReadCrtc(m, 0x35));
        Assert.Equal(5, m.Vga.SvgaBank);
        Crtc(m, 0x6A, 0x1F);
        Assert.Equal(0x1F, m.Vga.SvgaBank);

        // Sin S3 los índices extendidos no existen
        using var plain = NewMachine();
        plain.Io.Out8(0x3D4, 0x30);
        Assert.NotEqual(0xE1, plain.Io.In8(0x3D5));
    }

    [Fact]
    public void Vbe2_HighColorModeWithLinearFrameBuffer()
    {
        using var m = NewS3Machine();
        m.Memory.Write32(0x2000, BitConverter.ToUInt32("VBE2"u8));
        Load(m,
            0xBF, 0x00, 0x20, 0xB8, 0x00, 0x4F, 0xCD, 0x10, 0xA3, 0x00, 0x06, // 4F00h con "VBE2"
            0xB8, 0x02, 0x4F, 0xBB, 0x11, 0x41, 0xCD, 0x10, 0xA3, 0x02, 0x06, // 4F02h: 111h (640×480×16) lineal
            0xB9, 0x11, 0x01, 0xBF, 0x00, 0x22, 0xB8, 0x01, 0x4F, 0xCD, 0x10, 0xA3, 0x04, 0x06); // 4F01h → 2200h
        Assert.True(RunUntilFinished(m));
        Assert.Equal((0x004F, 0x004F, 0x004F), (m.Memory.Read16(0x600), m.Memory.Read16(0x602), m.Memory.Read16(0x604)));
        Assert.Equal(0x0200, m.Memory.Read16(0x2004));
        Assert.NotEqual(0u, m.Memory.Read32(0x2016)); // nombre del fabricante
        Assert.Equal(16, m.Memory.Read8(0x2200 + 25));
        Assert.Equal(6, m.Memory.Read8(0x2200 + 27)); // color directo
        Assert.Equal(0xE0000000u, m.Memory.Read32(0x2200 + 40));
        Assert.Equal(0x80, m.Memory.Read16(0x2200) & 0x80);

        // Un píxel rojo (5:6:5) escrito en el búfer lineal
        m.Memory.Write16(0xE0000000 + 10 * 1280 + 20 * 2, 0xF800);
        Assert.Equal(0x00, m.Vga.SvgaMemory[10 * 1280 + 40]);
        Assert.Equal(0xF8, m.Vga.SvgaMemory[10 * 1280 + 41]);
        var renderer = new ScreenRenderer();
        renderer.Render(m, true, true);
        Assert.Equal((640, 480), (renderer.Width, renderer.Height));
        Assert.Equal(0xFFFF0000u, renderer.Pixels[10 * 640 + 20]);
    }

    static void Out(PcMachine m, int port, int value) => m.Io.Out16((ushort)port, (ushort)value);

    static byte Pixel(PcMachine m, int x, int y) => m.Vga.SvgaMemory[y * 1024 + x];

    [Fact]
    public void Accelerator_FillsCopiesAndExpandsMonochromeData()
    {
        using var m = NewS3Machine();
        SetMode(m, 0x105); // 1024×768×8
        Unlock(m);

        // Relleno de rectángulo de 5 × 3 en (10, 20)
        Out(m, 0xA6E8, 0x2A);       // color de primer plano
        Out(m, 0xBAE8, 0x27);       // mezcla: color de primer plano, "fuente"
        Out(m, 0xBEE8, 0xA000);     // PIX_CNTL: siempre la mezcla de primer plano
        Out(m, 0x86E8, 10); Out(m, 0x82E8, 20);
        Out(m, 0x96E8, 4); Out(m, 0xBEE8, 0x0002);
        Out(m, 0x9AE8, 0x40B1);
        Assert.Equal(0x2A, Pixel(m, 10, 20));
        Assert.Equal(0x2A, Pixel(m, 14, 22));
        Assert.Equal(0, Pixel(m, 15, 20));
        Assert.Equal(0, Pixel(m, 10, 23));

        // El mismo relleno con XOR lo borra
        Out(m, 0xBAE8, 0x25);
        Out(m, 0x86E8, 10); Out(m, 0x82E8, 20);
        Out(m, 0x9AE8, 0x40B1);
        Assert.Equal(0, Pixel(m, 12, 21));

        // BitBlt de 8 × 1 de (0, 100) a (200, 300)
        for (int i = 0; i < 8; i++) m.Vga.SvgaMemory[100 * 1024 + i] = (byte)(i + 1);
        Out(m, 0xBAE8, 0x67);       // fuente: memoria de vídeo
        Out(m, 0x86E8, 0); Out(m, 0x82E8, 100);
        Out(m, 0x8EE8, 200); Out(m, 0x8AE8, 300);
        Out(m, 0x96E8, 7); Out(m, 0xBEE8, 0x0000);
        Out(m, 0x9AE8, 0xC0B1);
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], m.Vga.SvgaMemory.AsSpan(300 * 1024 + 200, 8).ToArray());

        // Expansión monocroma de 8 × 2 desde la CPU (bus de 8 bits)
        Out(m, 0xA6E8, 0x0F); Out(m, 0xA2E8, 0x01);
        Out(m, 0xBAE8, 0x27); Out(m, 0xB6E8, 0x07);
        Out(m, 0xBEE8, 0xA080);     // PIX_CNTL: los datos de la CPU eligen la mezcla
        Out(m, 0x86E8, 0); Out(m, 0x82E8, 400);
        Out(m, 0x96E8, 7); Out(m, 0xBEE8, 0x0001);
        Out(m, 0x9AE8, 0x41B1);
        m.Io.Out8(0xE2E8, 0xA5);
        m.Io.Out8(0xE2E8, 0x0F);
        Assert.Equal([0x0F, 1, 0x0F, 1, 1, 0x0F, 1, 0x0F], m.Vga.SvgaMemory.AsSpan(400 * 1024, 8).ToArray());
        Assert.Equal([1, 1, 1, 1, 0x0F, 0x0F, 0x0F, 0x0F], m.Vga.SvgaMemory.AsSpan(401 * 1024, 8).ToArray());

        // Líneas de Bresenham: horizontal de 10 píxeles y diagonal de 6
        Out(m, 0xBEE8, 0xA000);
        Out(m, 0x86E8, 0); Out(m, 0x82E8, 500);
        Out(m, 0x96E8, 9);
        Out(m, 0x8AE8, 0); Out(m, 0x8EE8, -20 & 0x3FFF); Out(m, 0x92E8, -10 & 0x3FFF);
        Out(m, 0x9AE8, 0x20B1);
        Assert.Equal(10, Enumerable.Range(0, 12).Count(x => Pixel(m, x, 500) == 0x0F));
        Out(m, 0x86E8, 0); Out(m, 0x82E8, 600);
        Out(m, 0x96E8, 5);
        Out(m, 0x8AE8, 10); Out(m, 0x8EE8, 0); Out(m, 0x92E8, 5);
        Out(m, 0x9AE8, 0x20B1);
        Assert.All(Enumerable.Range(0, 6), i => Assert.Equal(0x0F, Pixel(m, i, 600 + i)));
        Assert.Equal(0, Pixel(m, 1, 600));
    }

    [Fact]
    public void Accelerator_SixteenBitTransfersUseWholeWordsPerRow()
    {
        using var m = NewS3Machine();
        SetMode(m, 0x105);
        Unlock(m);
        // 3 píxeles por fila con bus de 16 bits: cada fila son dos palabras y el último byte se descarta
        Out(m, 0xBAE8, 0x47);       // fuente: datos de la CPU
        Out(m, 0xBEE8, 0xA000);
        Out(m, 0x86E8, 0); Out(m, 0x82E8, 10);
        Out(m, 0x96E8, 2); Out(m, 0xBEE8, 0x0001);
        Out(m, 0x9AE8, 0x43B1);
        foreach (ushort w in new ushort[] { 0x0201, 0xEE03, 0x0504, 0xEE06 }) m.Io.Out16(0xE2E8, w);
        Assert.Equal([1, 2, 3, 0], m.Vga.SvgaMemory.AsSpan(10 * 1024, 4).ToArray());
        Assert.Equal([4, 5, 6, 0], m.Vga.SvgaMemory.AsSpan(11 * 1024, 4).ToArray());
    }

    [Fact]
    public void HardwareCursor_IsDrawnOverTheImage()
    {
        using var m = NewS3Machine();
        SetMode(m, 0x101); // 640×480×8
        Unlock(m);
        const int address = 0xFF * 1024;
        for (int i = 0; i < 1024; i += 4)
        {
            m.Vga.SvgaMemory[address + i] = m.Vga.SvgaMemory[address + i + 1] = 0xFF; // AND: transparente
            m.Vga.SvgaMemory[address + i + 2] = m.Vga.SvgaMemory[address + i + 3] = 0x00;
        }
        // Primera fila, primeros 16 píxeles: color de primer plano
        m.Vga.SvgaMemory[address] = m.Vga.SvgaMemory[address + 1] = 0x00;
        m.Vga.SvgaMemory[address + 2] = m.Vga.SvgaMemory[address + 3] = 0xFF;
        Crtc(m, 0x4C, 0x00); Crtc(m, 0x4D, 0xFF);
        Crtc(m, 0x46, 0); Crtc(m, 0x47, 100);
        Crtc(m, 0x48, 0); Crtc(m, 0x49, 50);
        ReadCrtc(m, 0x45);
        Crtc(m, 0x4A, 0x0C);
        Crtc(m, 0x45, 0x01);

        var renderer = new ScreenRenderer();
        renderer.Render(m, true, true);
        uint background = renderer.Pixels[0];
        uint cursor = renderer.Pixels[50 * 640 + 100];
        Assert.NotEqual(background, cursor);
        Assert.Equal(cursor, renderer.Pixels[50 * 640 + 115]);
        Assert.Equal(background, renderer.Pixels[50 * 640 + 116]);
        Assert.Equal(background, renderer.Pixels[51 * 640 + 100]);
    }
}
