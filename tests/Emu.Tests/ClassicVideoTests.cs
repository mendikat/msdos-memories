using Emu.Core;
using Emu.Core.X86;
using Emu.Hardware;
using Emu.Machine;
using Emu.Machine.Video;
using static Emu.Tests.TestPrograms;

namespace Emu.Tests;

/// <summary>CGA, Tandy 1000 (vídeo y sonido) y Hercules: registros del 6845, modos propios y detección.</summary>
public class ClassicVideoTests
{
    static PcMachine NewMachine(VideoAdapter adapter, params byte[] code)
    {
        byte[] f16 = new byte[4096], f14 = new byte[3584], f8 = new byte[2048];
        Array.Fill(f16, (byte)0xFF, 0xDB * 16, 16);
        Array.Fill(f14, (byte)0xFF, 0xDB * 14, 14);
        Array.Fill(f8, (byte)0xFF, 0xDB * 8, 8);
        var m = new PcMachine(new MachineOptions { Cpu = CpuModel.I80386, CyclesPerMs = 5_000, Video = adapter, Fonts = new FontSet(f16, f14, f8, "prueba") });
        m.Run(m.Scheduler.MsToTicks(300));
        Run(m, code);
        return m;
    }

    static void Run(PcMachine m, params byte[] code)
    {
        if (code.Length == 0) return;
        Load(m, code);
        Assert.True(RunUntilFinished(m), "El programa no terminó");
    }

    static void Int10(PcMachine m, int ax, int bx = 0, int cx = 0, int dx = 0) => Run(m,
        0xB8, (byte)ax, (byte)(ax >> 8), 0xBB, (byte)bx, (byte)(bx >> 8), 0xB9, (byte)cx, (byte)(cx >> 8), 0xBA, (byte)dx, (byte)(dx >> 8), 0xCD, 0x10,
        0xA3, 0x00, 0x06, 0x89, 0x1E, 0x02, 0x06); // AX → [600h], BX → [602h]

    static ScreenRenderer Render(PcMachine m)
    {
        var r = new ScreenRenderer();
        r.Render(m, blinkOn: true, cursorOn: false);
        return r;
    }

    static uint Pixel(ScreenRenderer r, int x, int y) => r.Pixels[y * r.Width + x];

    [Fact]
    public void Cga_PortsChangeThePaletteAndTheMode()
    {
        using var m = NewMachine(VideoAdapter.Cga);
        Int10(m, 0x0004);
        m.Memory.Write8(0xB8000, 0b00_01_10_11);
        var r = Render(m);
        Assert.Equal((320, 200), (r.Width, r.Height));
        Assert.Equal([0xFF000000u, 0xFF55FFFFu, 0xFFFF55FFu, 0xFFFFFFFFu], Enumerable.Range(0, 4).Select(x => Pixel(r, x, 0)));
        m.Io.Out8(0x3D9, 0x01); // paleta 0 sin intensidad, fondo azul
        r = Render(m);
        Assert.Equal([0xFF0000AAu, 0xFF00AA00u, 0xFFAA0000u, 0xFFAA5500u], Enumerable.Range(0, 4).Select(x => Pixel(r, x, 0)));
        m.Io.Out8(0x3D8, 0x1A); // 640×200 sin pasar por la BIOS
        m.Io.Out8(0x3D9, 0x0E);
        r = Render(m);
        Assert.Equal((640, 200), (r.Width, r.Height));
        Assert.Equal((0xFF000000u, 0xFFFFFF55u), (Pixel(r, 0, 0), Pixel(r, 3, 0)));
    }

    [Fact]
    public void Cga_TextWithTwoLineRows_Is160x100()
    {
        // El truco de los 16 colores en CGA: filas de 2 líneas con el carácter DEh/DDh
        using var m = NewMachine(VideoAdapter.Cga);
        foreach (var (register, value) in new[] { (4, 0x7F), (6, 100), (7, 112), (9, 1) })
        {
            m.Io.Out8(0x3D4, (byte)register);
            m.Io.Out8(0x3D5, (byte)value);
        }
        m.Io.Out8(0x3D8, 0x09); // sin parpadeo: 16 fondos
        m.Memory.Write16(0xB8000 + 99 * 160, 0xE4DB);
        var r = Render(m);
        Assert.Equal((640, 200), (r.Width, r.Height));
        Assert.Equal(0xFFAA0000u, Pixel(r, 0, 198));
    }

    [Fact]
    public void Tandy_IsDetectedAndHasNoEga()
    {
        using var m = NewMachine(VideoAdapter.Tandy);
        Assert.Equal(0xFF, m.Memory.Read8(0xFFFFE));
        Assert.Equal(0x21, m.Memory.Read8(0xFC000));
        Int10(m, 0x1200, 0x0010);
        Assert.Equal(0x10, m.Memory.Read8(0x602));
        Int10(m, 0x1A00);
        Assert.NotEqual(0x1A, m.Memory.Read8(0x600));
        using var cga = NewMachine(VideoAdapter.Cga);
        Assert.NotEqual(0x21, cga.Memory.Read8(0xFC000));
    }

    [Theory]
    [InlineData(8, 160, 0xB8000u + 0x2000)]           // línea 1: segundo banco
    [InlineData(9, 320, 0xB8000u + 0x2000)]
    [InlineData(0x0A, 640, 0xB8000u + 0x2000)]
    public void Tandy_ModesDrawPixels(int mode, int width, uint addressOfLine1)
    {
        using var m = NewMachine(VideoAdapter.Tandy);
        Int10(m, mode);
        Assert.Equal(mode, m.Memory.Read8(0x449));
        int color = mode == 0x0A ? 3 : 12;
        Int10(m, 0x0C00 | color, 0, cx: 1, dx: 1);
        Int10(m, 0x0C00 | color, 0, cx: width - 1, dx: 199);
        Int10(m, 0x0D00, 0, cx: width - 1, dx: 199);
        Assert.Equal(color, m.Memory.Read8(0x600));
        Assert.Equal(mode == 0x0A ? 0x40 : 0x0C, m.Memory.Read8(addressOfLine1));
        var r = Render(m);
        Assert.Equal((width, 200), (r.Width, r.Height));
        uint expected = mode == 0x0A ? 0xFF00AAAA : 0xFFFF5555;
        Assert.Equal((0xFF000000u, expected), (Pixel(r, 0, 1), Pixel(r, 1, 1)));
        Assert.Equal((0xFF000000u, expected), (Pixel(r, width - 2, 199), Pixel(r, width - 1, 199)));
    }

    [Fact]
    public void Tandy_PaletteAndPages()
    {
        using var m = NewMachine(VideoAdapter.Tandy);
        Int10(m, 0x0009);
        m.Memory.Write8(0xB8000, 0x12);
        m.Io.Out8(0x3DA, 0x11); m.Io.Out8(0x3DE, 0x0E); // color 1 → amarillo, por los puertos
        Int10(m, 0x1000, 0x0402);                       // color 2 → rojo, por la BIOS
        var r = Render(m);
        Assert.Equal((0xFFFFFF55u, 0xFFAA0000u), (Pixel(r, 0, 0), Pixel(r, 1, 0)));

        // La CPU escribe en otra página mientras se ve la primera, y después se cambia
        Int10(m, 0x0581, 0x0004);
        Assert.Equal(0x0604, m.Memory.Read16(0x602));
        m.Memory.Write8(0xB8000, 0xF0);
        Assert.Equal(0xFFFFFF55u, Pixel(Render(m), 0, 0));
        Int10(m, 0x0582, 0x0400);
        Assert.Equal(0xFFFFFFFFu, Pixel(Render(m), 0, 0));
    }

    [Fact]
    public void Tandy_SoundPlaysThreeVoices()
    {
        using var m = NewMachine(VideoAdapter.Tandy);
        DrainAudio(m);
        int period = 254; // 3579545 / 32 / 254 = 440 Hz
        m.Io.Out8(0xC0, (byte)(0x80 | period & 0x0F));
        m.Io.Out8(0xC0, (byte)(period >> 4));
        m.Io.Out8(0xC0, 0x90); // volumen máximo en la voz 1
        m.Run(m.Scheduler.MsToTicks(500));
        var wave = DrainAudio(m);
        int crossings = wave.Zip(wave.Skip(1)).Count(p => p.First < 0 && p.Second >= 0);
        Assert.Equal(440, crossings * 44_100.0 / wave.Length, 5.0);
        m.Io.Out8(0xC0, 0x9F); // callada
        m.Io.Out8(0xC0, 0xE4); m.Io.Out8(0xC0, 0xF0); // ruido blanco
        m.Run(m.Scheduler.MsToTicks(100));
        Assert.True(DrainAudio(m).Distinct().Count() > 10);
        m.Io.Out8(0xC0, 0xFF);
        DrainAudio(m);
        m.Run(m.Scheduler.MsToTicks(50));
        Assert.All(DrainAudio(m), v => Assert.Equal(0, v));
    }

    [Fact]
    public void Hercules_TextIsMonochrome()
    {
        using var m = NewMachine(VideoAdapter.Hercules);
        Assert.Equal(0x30, m.Memory.Read8(0x410) & 0x30);
        Assert.Equal(0x3B4, m.Memory.Read16(0x463));
        Int10(m, 0x0003); // pide color: sigue en el 7
        Assert.Equal(7, m.Memory.Read8(0x449));
        m.Memory.Write16(0xB0000, 0x07DB);
        m.Memory.Write16(0xB0002, 0x7020); // inverso
        m.Memory.Write16(0xB0004, 0x0120); // subrayado
        var r = Render(m);
        Assert.Equal((720, 350), (r.Width, r.Height));
        Assert.Equal(0xFFAAAAAAu, Pixel(r, 0, 0));
        Assert.Equal(0xFFAAAAAAu, Pixel(r, 9, 0));
        Assert.Equal((0xFF000000u, 0xFFAAAAAAu), (Pixel(r, 18, 0), Pixel(r, 18, 13)));
        r.TextForeground = 0xFF33FF66; // fósforo verde
        r.Render(m, true, false);
        Assert.Equal(0xFF33FF66u, Pixel(r, 0, 0));
        Assert.StartsWith("·", ScreenRenderer.GetTextLines(m)[0]);
    }

    [Fact]
    public void Hercules_GraphicsAndDetection()
    {
        using var m = NewMachine(VideoAdapter.Hercules);
        // Detección clásica: el bit 7 de 3BAh cambia con el retrazo vertical
        var seen = new HashSet<int>();
        for (int i = 0; i < 300; i++)
        {
            seen.Add(m.Io.In8(0x3BA) & 0x80);
            m.Run(m.Scheduler.MsToTicks(0.1));
        }
        Assert.Equal(2, seen.Count);

        void Crtc(params byte[] values) { for (int i = 0; i < values.Length; i++) { m.Io.Out8(0x3B4, (byte)i); m.Io.Out8(0x3B5, values[i]); } }
        Crtc(0x35, 0x2D, 0x2E, 0x07, 0x5B, 0x02, 0x57, 0x57, 0x02, 0x03);
        m.Io.Out8(0x3B8, 0x0A);
        Assert.False(m.IsGraphicsMode); // hasta que 3BFh lo permita
        m.Io.Out8(0x3BF, 0x03);
        Assert.True(m.IsGraphicsMode);
        for (uint a = 0xB0000; a < 0xC0000; a++) m.Memory.Write8(a, 0);
        m.Memory.Write8(0xB0000 + 3 * 0x2000 + 86 * 90 + 89, 0x01); // último punto: línea 347, columna 719
        m.Memory.Write8(0xB8000, 0x80);
        var r = Render(m);
        Assert.Equal((720, 348), (r.Width, r.Height));
        Assert.Equal(0xFFFFFFFFu, Pixel(r, 719, 347));
        Assert.Equal(0xFF000000u, Pixel(r, 0, 0));
        m.Io.Out8(0x3B8, 0x8A); // segunda página
        Assert.Equal(0xFFFFFFFFu, Pixel(Render(m), 0, 0));
    }

    [SkippableImageFact("hd622.img")]
    public void Dos_BootsWithEachAdapter()
    {
        foreach (var adapter in new[] { VideoAdapter.Tandy, VideoAdapter.Hercules, VideoAdapter.Cga })
        {
            using var m = MachineTests.Boot("hd622.img", CpuModel.I80386, autoexec: "@ECHO OFF\r\nPROMPT $p$g\r\nPATH C:\\DOS\r\n", video: adapter);
            Assert.True(MachineTests.RunUntil(m, @"C:\>", 40), $"{adapter}:\n" + string.Join('\n', ScreenRenderer.GetTextLines(m)));
        }
    }
}
