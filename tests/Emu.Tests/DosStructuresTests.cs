using Emu.Machine.Dos;

namespace Emu.Tests;

/// <summary>Estructuras internas de DOS: formatos de DOS 3.x (CDS de 51h bytes) y de DOS 4.0+ (58h).</summary>
public class DosStructuresTests
{
    const ushort DosDs = 0x028E;
    const uint Lol = (DosDs << 4) + 0x26, Cds = 0x10320;

    static byte[] FakeDos(int cdsEntrySize)
    {
        var mem = new byte[0x100000];
        uint nul = Lol + 0x22;
        mem[nul + 4] = 0x04;
        mem[nul + 5] = 0x80;
        "NUL     "u8.CopyTo(mem.AsSpan((int)nul + 0x0A));
        mem[Lol + 0x21] = 26;                                   // LASTDRIVE=Z
        BitConverter.GetBytes(0x10000320u).CopyTo(mem, Lol + 0x16); // CDS en 1000:0320
        for (int d = 0; d < 3; d++)
        {
            uint e = Cds + (uint)(d * cdsEntrySize);
            mem[e] = (byte)('A' + d);
            mem[e + 1] = (byte)':';
            mem[e + 2] = (byte)'\\';
        }
        return mem;
    }

    [Fact]
    public void Dos3_UsesShortCdsAndSdaAt02CE()
    {
        var mem = FakeDos(0x51);
        var dos = DosStructures.Find(a => mem[a])!;
        Assert.True(dos.IsDos3);
        Assert.Equal(0x51, dos.CdsEntrySize);
        Assert.Equal(Cds + 2 * 0x51u, dos.CdsEntry(2));
        uint sda = (DosDs << 4) + 0x2CEu;
        Assert.Equal(sda, dos.Sda);
        Assert.Equal(sda + 0x0C, dos.SdaField(0x0C));   // DTA
        Assert.Equal(sda + 0x92, dos.SdaField(0x9E));   // primer nombre de fichero
        Assert.Equal(sda + 0x1A7, dos.SdaField(0x1B3)); // entrada encontrada
        Assert.Equal(sda + 0x218, dos.SdaField(0x22B)); // nombre FCB
        Assert.Equal(sda + 0x23B, dos.SdaField(0x24E)); // modo de apertura
    }

    [Fact]
    public void Dos4_KeepsStandardLayout()
    {
        var mem = FakeDos(0x58);
        var dos = DosStructures.Find(a => mem[a])!;
        Assert.False(dos.IsDos3);
        Assert.Equal(0x58, dos.CdsEntrySize);
        uint sda = (DosDs << 4) + 0x320u;
        Assert.Equal(sda, dos.Sda);
        Assert.Equal(sda + 0x9E, dos.SdaField(0x9E));
        Assert.Equal(sda + 0x24E, dos.SdaField(0x24E));
    }
}
