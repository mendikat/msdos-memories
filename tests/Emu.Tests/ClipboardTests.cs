using Emu.Machine.Video;
using static Emu.Tests.TestPrograms;

namespace Emu.Tests;

/// <summary>Copiar el texto de la pantalla y pegar texto tecleándolo en DOS.</summary>
public class ClipboardTests
{
    [Fact]
    public void CodePage437_RoundTripsEveryCharacter()
    {
        for (int b = 0x20; b < 0xFF; b++)
            Assert.Equal((byte)b, TextClipboard.ToDos(TextClipboard.ToUnicode((byte)b)));
        Assert.Equal('ñ', TextClipboard.ToUnicode(0xA4));
        Assert.Equal('╔', TextClipboard.ToUnicode(0xC9));
        Assert.Equal('☺', TextClipboard.ToUnicode(0x01));
        Assert.Equal((byte)'\'', TextClipboard.ToDos('’'));
        Assert.Null(TextClipboard.ToDos('漢'));
    }

    [Fact]
    public void TypedText_UsesEnterForNewLinesAndCodePage437()
    {
        string typed = TextClipboard.ToTypedText("dir\r\nAño\tá\n€😀");
        Assert.Equal("dir\rA¤o\t \rE?", typed);
    }

    [Fact]
    public void ScreenText_IsCopiedWithBoxDrawingAndAccents()
    {
        using var m = NewMachine();
        void Put(int row, int col, params byte[] chars)
        {
            for (int i = 0; i < chars.Length; i++) m.Memory.Write16(0xB8000u + (uint)((row * 80 + col + i) * 2), (ushort)(0x0700 | chars[i]));
        }
        for (uint a = 0xB8000; a < 0xB8000 + 80 * 25 * 2; a += 2) m.Memory.Write16(a, 0x0720);
        Put(0, 0, 0xC9, 0xCD, 0xBB);
        Put(1, 0, 0xBA, (byte)'A', 0xBA);
        Put(2, 5, (byte)'E', (byte)'s', (byte)'p', 0xA0, 0xA4, (byte)'a');

        string all = TextClipboard.GetText(m);
        Assert.Equal(["╔═╗", "║A║", "     Espáña"], all.Split(Environment.NewLine));
        Assert.Equal("Espáña", TextClipboard.GetText(m, 5, 2, 20, 2));
        Assert.Equal("═" + Environment.NewLine + "A", TextClipboard.GetText(m, 1, 0, 1, 1));
    }

    [Fact]
    public void PastedText_ReachesProgramsThroughInt16()
    {
        using var m = NewMachine();
        Load(m,
            0xB9, 0x06, 0x00,       // mov cx,6
            0xBF, 0x00, 0x07,       // mov di,0700h
            0xB4, 0x00,             // mov ah,0
            0xCD, 0x16,             // int 16h
            0xAA,                   // stosb
            0xE2, 0xF9);            // loop
        m.Bios.PasteText("Año\r\nü!");
        Assert.True(RunUntilFinished(m));
        Assert.Equal([(byte)'A', 0xA4, (byte)'o', 0x0D, 0x81, (byte)'!'],
            Enumerable.Range(0, 6).Select(i => m.Memory.Read8(0x700 + (uint)i)).ToArray());
        Assert.False(m.Bios.IsTyping);
    }
}
