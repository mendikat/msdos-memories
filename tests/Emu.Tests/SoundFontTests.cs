using System.Text;
using Emu.Hardware.Audio;
using Emu.Machine;
using Emu.Machine.Snapshots;
using static Emu.Tests.TestPrograms;

namespace Emu.Tests;

/// <summary>Sintetizador MIDI con una SoundFont mínima hecha aquí: un tono de 441 Hz en bucle y un golpe de batería.</summary>
public class SoundFontTests
{
    /// <summary>
    /// Programa 0: el tono, hasta la nota 100. Programa 5: el mismo, una octava más arriba (afinado por el preset).
    /// Batería: nota 42 y 46 del mismo grupo exclusivo, en bucle.
    /// </summary>
    static byte[] BuildFont(int sampleType = 1)
    {
        const int Cycle = 100; // 441 Hz a 44100
        var samples = new short[Cycle * 10 + 46];
        for (int i = 0; i < Cycle * 10; i++) samples[i] = (short)(Math.Sin(2 * Math.PI * i / Cycle) * 30_000);

        static byte[] Make(Action<BinaryWriter> write)
        {
            var stream = new MemoryStream();
            using var w = new BinaryWriter(stream);
            write(w);
            w.Flush();
            return stream.ToArray();
        }
        static byte[] Chunk(string id, byte[] data) => [.. Encoding.ASCII.GetBytes(id), .. BitConverter.GetBytes(data.Length), .. data, .. new byte[data.Length & 1]];
        static byte[] List(string id, params byte[][] chunks) => Chunk("LIST", [.. Encoding.ASCII.GetBytes(id), .. chunks.SelectMany(c => c)]);
        static void Name(BinaryWriter w, string name) => w.Write(Encoding.ASCII.GetBytes(name.PadRight(20, '\0')));
        static byte[] Words(params int[] words) => Make(w => { foreach (int v in words) w.Write((ushort)v); });

        var phdr = Make(w =>
        {
            foreach (var (name, program, bank, bag) in new[] { ("Tono", 0, 0, 0), ("Octava", 5, 0, 1), ("Bateria", 0, 128, 2), ("EOP", 0, 0, 3) })
            {
                Name(w, name);
                w.Write((ushort)program); w.Write((ushort)bank); w.Write((ushort)bag);
                w.Write(0); w.Write(0); w.Write(0);
            }
        });
        var pbag = Words(0, 0, 1, 0, 3, 0, 4, 0);
        var pgen = Words(41, 0, /* octava */ 51, 12, 41, 0, /* batería */ 41, 1, 0, 0);
        var inst = Make(w =>
        {
            Name(w, "Tono"); w.Write((ushort)0);
            Name(w, "Charles"); w.Write((ushort)1);
            Name(w, "EOI"); w.Write((ushort)3);
        });
        var ibag = Words(0, 0, 4, 0, 8, 0, 12, 0);
        var igen = Words(
            43, 100 << 8, 54, 1, 38, 0xFFFF & -7973, /* 10 ms */ 53, 0,
            43, 42 | 42 << 8, 54, 1, 57, 1, 53, 0,
            43, 46 | 46 << 8, 54, 1, 57, 1, 53, 0,
            0, 0);
        var shdr = Make(w =>
        {
            Name(w, "seno");
            w.Write(0); w.Write(Cycle * 10); w.Write(Cycle * 2); w.Write(Cycle * 8); w.Write(44_100);
            w.Write((byte)69); w.Write((sbyte)0); w.Write((ushort)0); w.Write((ushort)sampleType);
            Name(w, "EOS"); w.Write(new byte[26]);
        });
        byte[] body =
        [
            .. "sfbk"u8,
            .. List("INFO", Chunk("ifil", Words(2, 1)), Chunk("INAM", "Prueba\0\0"u8.ToArray())),
            .. List("sdta", Chunk("smpl", Make(w => { foreach (short s in samples) w.Write(s); }))),
            .. List("pdta", Chunk("phdr", phdr), Chunk("pbag", pbag), Chunk("pmod", new byte[10]), Chunk("pgen", pgen), Chunk("inst", inst),
                Chunk("ibag", ibag), Chunk("imod", new byte[10]), Chunk("igen", igen), Chunk("shdr", shdr)),
        ];
        return Chunk("RIFF", body);
    }

    static SoundFontSynth NewSynth() => new(SoundFont.Load(new MemoryStream(BuildFont())));

    static (float[] Left, float[] Right) Render(SoundFontSynth synth, double ms)
    {
        var left = new float[(int)(ms * 44.1)];
        var right = new float[left.Length];
        synth.RenderStereo(left, right, 0);
        return (left, right);
    }

    static double Frequency(float[] wave)
    {
        int crossings = 0;
        for (int i = 1; i < wave.Length; i++) if (wave[i - 1] < 0 && wave[i] >= 0) crossings++;
        return crossings * 44_100.0 / wave.Length;
    }

    static void Dry(SoundFontSynth s) => s.Send(0x5BB0); // sin reverberación en el canal 1

    [Fact]
    public void Font_IsLoadedWithItsPresets()
    {
        var font = SoundFont.Load(new MemoryStream(BuildFont()));
        Assert.Equal("Prueba", font.Name);
        Assert.Equal(3, font.Presets.Count);
        Assert.Equal("Octava", font.Find(0, 5, drums: false)!.Name);
        Assert.Equal("Octava", font.Find(8, 5, drums: false)!.Name); // variación desconocida
        Assert.Equal("Tono", font.Find(0, 77, drums: false)!.Name);
        Assert.Equal("Bateria", font.Find(0, 25, drums: true)!.Name);
    }

    [Fact]
    public void InvalidFonts_AreRejected()
    {
        Assert.Throws<InvalidDataException>(() => SoundFont.Load(new MemoryStream(new byte[100])));
        Assert.Contains(".sf3", Assert.Throws<InvalidDataException>(() => SoundFont.Load(new MemoryStream(BuildFont(0x11)))).Message);
        var font = BuildFont();
        for (int length = 12; length < font.Length; length += 97) // cortada por cualquier sitio: error claro, no una excepción rara
            Assert.Throws<InvalidDataException>(() => SoundFont.Load(new MemoryStream(font[..length])));
    }

    [Fact]
    public void Notes_HaveTheRightPitchAndEnd()
    {
        var synth = NewSynth();
        Dry(synth);
        synth.Send(0x64_45_90); // nota 69
        Assert.Equal(441, Frequency(Render(synth, 1000).Left), 2.0);
        synth.Send(0x00_45_90); // fuera
        Render(synth, 50);
        Assert.Equal(0, synth.ActiveVoices);
        Assert.True(Render(synth, 100).Left.Max() < 1e-4);

        synth.Send(0x05_C0);     // el preset sube una octava
        synth.Send(0x64_45_90);
        Assert.Equal(882, Frequency(Render(synth, 1000).Left), 2.0);
        synth.Send(0x7F_7F_E0);  // rueda de tono arriba: dos semitonos
        Assert.Equal(882 * Math.Pow(2, 2 / 12.0), Frequency(Render(synth, 1000).Left), 2.0);

        synth.Send(0x64_65_90);  // la nota 101 está fuera de la zona
        Assert.Equal(1, synth.ActiveVoices);
    }

    [Fact]
    public void Controllers_ChangeVolumePanAndPedal()
    {
        var synth = NewSynth();
        Dry(synth);
        synth.Send(0x7F_45_90);
        var (left, right) = Render(synth, 100);
        Assert.Equal(left.Max(), right.Max(), 3);
        float full = left.Max();
        synth.Send(0x32_07_B0); // volumen 50 de 100: un cuarto
        Render(synth, 10);
        Assert.Equal(full / 4, Render(synth, 100).Left.Max(), 2);
        synth.Send(0x00_0A_B0); // todo a la izquierda
        Render(synth, 10);
        (left, right) = Render(synth, 100);
        Assert.True(left.Max() > 0.01 && right.Max() < 1e-3);

        synth.Send(0x7F_40_B0); // pedal pisado: la nota sigue al soltar la tecla
        synth.Send(0x00_45_80);
        Render(synth, 100);
        Assert.Equal(1, synth.ActiveVoices);
        synth.Send(0x00_40_B0);
        Render(synth, 100);
        Assert.Equal(0, synth.ActiveVoices);
    }

    [Fact]
    public void ExclusiveClass_CutsTheOtherNote_AndResetSilences()
    {
        var synth = NewSynth();
        synth.Send(0x64_2E_99); // charles abierto
        Render(synth, 50);
        synth.Send(0x64_2A_99); // cerrado
        Render(synth, 100);
        Assert.Equal(1, synth.ActiveVoices);
        for (uint key = 0; key < 100; key++) { synth.Send(0x64_00_90 | key << 8); synth.Send(0x64_00_91 | key << 8); }
        Assert.Equal(128, synth.ActiveVoices); // límite de voces
        var (left, _) = Render(synth, 50);
        Assert.All(left, v => Assert.True(float.IsFinite(v)));
        synth.SendSysEx([0xF0, 0x7E, 0x7F, 0x09, 0x01, 0xF7]);
        Assert.Equal(0, synth.ActiveVoices);
    }

    [Fact]
    public void Game_PlaysThroughTheMixer_AndSnapshotsDoNotCarryTheFont()
    {
        using var m = NewMachine();
        var synth = NewSynth();
        m.Mpu401.Output = synth;
        m.Mixer.External = synth;
        DrainAudio(m);
        void Midi(params byte[] bytes) { foreach (byte b in bytes) m.Io.Out8(0x330, b); }
        Midi(0xB0, 11, 0, 0xB0, 1, 127, 0xB0, 121, 0); // apagado y reiniciado: no debe repetirse al conectar otra salida
        Midi(0xC0, 5, 0xB0, 7, 90, 0x90, 69, 100);
        m.Run(m.Scheduler.MsToTicks(500));
        Assert.Equal(882, Frequency(DrainAudio(m)), 4.0);

        using var stream = new MemoryStream();
        MachineSnapshot.Save(m, new SnapshotInfo(), stream);
        stream.Position = 0;
        using var copy = MachineSnapshot.Load(stream, _ => throw new InvalidOperationException()).Machine;
        Assert.Null(copy.Mpu401.Output);
        Assert.Null(copy.Mixer.External);
        // Al conectar otro sintetizador recibe el instrumento que había elegido el juego
        var other = new Recorder();
        copy.Mpu401.Output = other;
        Assert.Equal([0x5A_07_B0u, 0x05_C0u], other.Messages);
    }

    sealed class Recorder : IMidiOutput
    {
        public List<uint> Messages { get; } = [];
        public void Send(uint message) => Messages.Add(message);
        public void SendSysEx(ReadOnlySpan<byte> message) { }
    }
}
