using Emu.Hardware.Audio;
using Emu.Machine;
using static Emu.Tests.TestPrograms;

namespace Emu.Tests;

/// <summary>ADPCM de la Sound Blaster: el decodificador y su reproducción por DMA en los tres formatos.</summary>
public class AdpcmTests
{
    // Diferencias positivas de cada paso, escritas a mano (el decodificador las calcula)
    static int[][] Deltas(int samplesPerByte) => samplesPerByte switch
    {
        2 => [[0, 1, 2, 3, 4, 5, 6, 7], [1, 3, 5, 7, 9, 11, 13, 15], [2, 6, 10, 14, 18, 22, 26, 30], [4, 12, 20, 28, 36, 44, 52, 60]],
        3 => [[0, 1, 2, 3], [1, 3, 5, 7], [2, 6, 10, 14], [4, 12, 20, 28], [5, 15, 25, 35]],
        _ => [[0, 1], [1, 3], [2, 6], [4, 12], [8, 24], [16, 48]],
    };

    /// <summary>Codifica eligiendo en cada muestra el código más cercano. Devuelve los bytes y lo que debe oírse.</summary>
    static (byte[] Data, byte[] Expected) Encode(byte[] pcm, int samplesPerByte, byte reference)
    {
        var deltas = Deltas(samplesPerByte);
        int grow = samplesPerByte switch { 2 => 5, 3 => 3, _ => 1 };
        int signBit = samplesPerByte switch { 2 => 8, 3 => 4, _ => 2 };
        int[] shifts = samplesPerByte switch { 2 => [4, 0], 3 => [5, 2, -1], _ => [6, 4, 2, 0] };
        int level = reference, step = 0;
        var data = new byte[pcm.Length / samplesPerByte];
        var expected = new byte[data.Length * samplesPerByte];
        for (int i = 0; i < expected.Length; i++)
        {
            int shift = shifts[i % samplesPerByte], best = 0, bestLevel = 0, bestError = int.MaxValue;
            for (int code = 0; code < signBit * 2; code++)
            {
                if (shift < 0 && (code & 1) != 0) continue; // a la tercera de 2,6 bits le falta el bit bajo
                int delta = deltas[step][code & (signBit - 1)];
                int next = Math.Clamp(level + ((code & signBit) != 0 ? -delta : delta), 0, 255);
                int error = Math.Abs(next - pcm[i]);
                if (error < bestError) (best, bestLevel, bestError) = (code, next, error);
            }
            data[i / samplesPerByte] |= (byte)(shift < 0 ? best >> 1 : best << shift);
            level = bestLevel;
            expected[i] = (byte)level;
            int magnitude = best & (signBit - 1);
            if (magnitude >= grow) step = Math.Min(step + 1, deltas.Length - 1);
            else if (magnitude == 0) step = Math.Max(step - 1, 0);
        }
        return (data, expected);
    }

    static byte[] Sine(int samples, double period, double amplitude) =>
        [.. Enumerable.Range(0, samples).Select(i => (byte)Math.Round(128 + amplitude * Math.Sin(2 * Math.PI * i / period)))];

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Decoder_FollowsTheTablesOfEachFormat(int samplesPerByte)
    {
        // Ruido a saltos: recorre todos los pasos y los topes de 0 y 255
        var random = new Random(1234);
        int value = 128;
        var pcm = new byte[1200];
        for (int i = 0; i < pcm.Length; i++)
        {
            if (i % 12 == 0) value = random.Next(256);
            pcm[i] = (byte)value;
        }
        var (data, expected) = Encode(pcm, samplesPerByte, reference: 40);

        var adpcm = new CreativeAdpcm();
        adpcm.SetReference(40);
        adpcm.Start(samplesPerByte);
        var decoded = new List<byte>();
        foreach (byte b in data)
        {
            adpcm.Load(b);
            while (adpcm.Pending > 0) decoded.Add(adpcm.Next());
        }
        Assert.Equal(expected, decoded);
    }

    [Fact]
    public void Decoder_KnownCodes()
    {
        var adpcm = new CreativeAdpcm();
        adpcm.Start(2);
        adpcm.SetReference(128);
        adpcm.Load(0x7F); // +7 (el paso sube) y luego −15
        Assert.Equal(135, adpcm.Next());
        Assert.Equal(120, adpcm.Next());
        adpcm.Load(0x08); // paso 2: +2 (el paso baja a 1) y −1
        Assert.Equal(122, adpcm.Next());
        Assert.Equal(121, adpcm.Next());
    }

    static void SetupDma(PcMachine m, int length, bool autoInit)
    {
        var io = m.Io;
        io.Out8(0x0A, 0x05);
        io.Out8(0x0C, 0);
        io.Out8(0x0B, (byte)(autoInit ? 0x59 : 0x49));
        io.Out8(0x02, 0x00); io.Out8(0x02, 0x00);
        io.Out8(0x83, 0x02); // 2000:0000
        io.Out8(0x03, (byte)(length - 1)); io.Out8(0x03, (byte)((length - 1) >> 8));
        io.Out8(0x0A, 0x01);
    }

    static PcMachine Blaster(byte[] data, bool autoInit = false)
    {
        var m = NewMachine();
        for (int i = 0; i < data.Length; i++) m.Memory.Write8(0x20000u + (uint)i, data[i]);
        SetupDma(m, data.Length, autoInit);
        m.Io.Out8(0x226, 1); m.Io.Out8(0x226, 0); m.Io.In8(0x22A);
        Dsp(m, 0xD1, 0x40, 156); // altavoz y 10 kHz
        DrainAudio(m);
        return m;
    }

    static void Dsp(PcMachine m, params byte[] bytes)
    {
        foreach (byte b in bytes) m.Io.Out8(0x22C, b);
    }

    static int Crossings(ReadOnlySpan<float> s)
    {
        int n = 0;
        for (int i = 1; i < s.Length; i++) if (s[i - 1] < 0 && s[i] >= 0) n++;
        return n;
    }

    [Theory]
    [InlineData(0x75, 2)]
    [InlineData(0x77, 3)]
    [InlineData(0x17, 4)]
    public void Dma_PlaysAdpcm_WithTheRightPitchAndDuration(byte command, int samplesPerByte)
    {
        // 1200 muestras a 10 kHz = 120 ms de un tono de 250 Hz, tras el byte de referencia
        var (data, _) = Encode(Sine(1200, period: 40, amplitude: 60), samplesPerByte, reference: 128);
        using var m = Blaster([128, .. data]);
        int length = data.Length; // la orden lleva la longitud menos uno; con la referencia hay uno más
        Dsp(m, command, (byte)length, (byte)(length >> 8));

        m.Run(m.Scheduler.MsToTicks(110));
        Assert.False(m.SoundBlaster!.IrqPending);
        var samples = DrainAudio(m);
        m.Run(m.Scheduler.MsToTicks(15));
        Assert.True(m.SoundBlaster.IrqPending);
        Assert.False(m.SoundBlaster.Playing);

        var tone = samples.AsSpan(0, AudioMixer.SampleRate / 10); // 100 ms: 25 ciclos
        Assert.InRange(Crossings(tone), 23, 27);
        Assert.True(tone.ToArray().Max() > 0.05f, "No suena");
    }

    [Fact]
    public void Dma_BlockWithoutReference_ContinuesFromThePreviousOne()
    {
        // El mismo tono partido en dos bloques: 75h (con referencia) y 74h (sigue desde la última muestra)
        var (data, expected) = Encode(Sine(800, 40, 60), 2, reference: 128);
        using var m = Blaster([128, .. data[..210]]);
        Dsp(m, 0x75, 210, 0);
        m.Run(m.Scheduler.MsToTicks(50));
        Assert.False(m.SoundBlaster!.Playing);
        m.Io.In8(0x22E);

        for (int i = 210; i < 400; i++) m.Memory.Write8(0x20000u + (uint)(i - 210), data[i]);
        SetupDma(m, 190, autoInit: false);
        DrainAudio(m);
        Dsp(m, 0x74, 189, 0); // 38 ms
        m.Run(m.Scheduler.MsToTicks(30));
        Assert.True(m.SoundBlaster.Playing);
        var samples = DrainAudio(m);
        m.Run(m.Scheduler.MsToTicks(12));
        Assert.True(m.SoundBlaster.IrqPending);

        // Perder la referencia o el paso desplazaría el tono: debe quedar centrado, como el original
        var cycles = samples.AsSpan(AudioMixer.SampleRate / 250, AudioMixer.SampleRate / 250 * 5).ToArray();
        Assert.InRange(expected.Skip(440).Take(200).Average(b => (double)b), 124, 132);
        Assert.InRange(cycles.Average() / cycles.Max(), -0.15, 0.15);
    }

    [Fact]
    public void Dma_AutoInit_RepeatsBlocks_AndThePauseKeepsTheDuration()
    {
        var (data, _) = Encode(Sine(1998, 40, 60), 2, reference: 128);
        using var m = Blaster([128, .. data], autoInit: true); // 1000 bytes
        Dsp(m, 0x48, 499 & 0xFF, 499 >> 8, 0x7D); // bloques de 500 bytes: 100 ms
        int irqs = 0;
        for (int t = 0; t < 350; t += 5)
        {
            m.Run(m.Scheduler.MsToTicks(5));
            if (m.SoundBlaster!.IrqPending) { irqs++; m.Io.In8(0x22E); }
        }
        Assert.Equal(3, irqs);

        Dsp(m, 0xD0); // a mitad del cuarto bloque
        m.Run(m.Scheduler.MsToTicks(200));
        Assert.False(m.SoundBlaster!.IrqPending);
        Dsp(m, 0xD4);
        m.Run(m.Scheduler.MsToTicks(40));
        Assert.False(m.SoundBlaster.IrqPending);
        m.Run(m.Scheduler.MsToTicks(20));
        Assert.True(m.SoundBlaster.IrqPending);
    }
}
