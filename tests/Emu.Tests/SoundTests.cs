using Emu.Core;
using Emu.Core.Timing;
using Emu.Core.X86;
using Emu.Hardware.Audio;
using Emu.Machine;
using Emu.Machine.Video;
using static Emu.Tests.TestPrograms;

namespace Emu.Tests;

/// <summary>Fase 7: altavoz, AdLib (OPL2), Sound Blaster con DMA y ratón INT 33h.</summary>
public class SoundTests
{
    #region Utilidades de señal

    static double Rms(ReadOnlySpan<float> s)
    {
        double sum = 0;
        foreach (float v in s) sum += v * v;
        return s.Length == 0 ? 0 : Math.Sqrt(sum / s.Length);
    }

    /// <summary>Frecuencia aproximada a partir de los cruces por cero ascendentes.</summary>
    static double Frequency(ReadOnlySpan<float> s)
    {
        int crossings = 0;
        for (int i = 1; i < s.Length; i++) if (s[i - 1] < 0 && s[i] >= 0) crossings++;
        return crossings * (double)AudioMixer.SampleRate / s.Length;
    }

    /// <summary>
    /// Fracción de la energía que NO está en armónicos de <paramref name="fundamental"/> (±1 casilla de la FFT):
    /// ruido, aliasing y distorsión. Una señal limpia da un valor muy bajo.
    /// </summary>
    static double NoiseRatio(ReadOnlySpan<float> s, double fundamental, double maxHz = 8000)
    {
        const int n = 16384;
        var re = new double[n];
        var im = new double[n];
        for (int i = 0; i < n; i++) re[i] = s[i] * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1))); // ventana de Hann
        Fft(re, im);
        double binHz = (double)AudioMixer.SampleRate / n, harmonic = 0, total = 0;
        for (int k = 2; k < n / 2 && k * binHz <= maxHz; k++) // sin la continua; solo la banda audible que molesta
        {
            double e = re[k] * re[k] + im[k] * im[k];
            total += e;
            double h = k * binHz / fundamental;
            if (Math.Abs(h - Math.Round(h)) * fundamental <= 3 * binHz && Math.Round(h) >= 1) harmonic += e;
        }
        return 1 - harmonic / total;
    }

    static void Fft(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double angle = -2 * Math.PI / len;
            for (int i = 0; i < n; i += len)
                for (int k = 0; k < len / 2; k++)
                {
                    double wr = Math.Cos(angle * k), wi = Math.Sin(angle * k);
                    int a = i + k, b = a + len / 2;
                    double xr = re[b] * wr - im[b] * wi, xi = re[b] * wi + im[b] * wr;
                    re[b] = re[a] - xr; im[b] = im[a] - xi;
                    re[a] += xr; im[a] += xi;
                }
        }
    }

    #endregion

    #region OPL2

    sealed class Clock
    {
        public double Ms;
    }

    [Fact]
    public void Opl2_TimerDetectionSequenceLikeAdLibDrivers()
    {
        var clock = new Clock();
        var opl = new Opl3(() => clock.Ms, opl3: false);
        opl.WriteRegister(4, 0x60);
        opl.WriteRegister(4, 0x80);
        Assert.Equal(0x00, opl.In8(0x388) & 0xE0);
        opl.WriteRegister(2, 0xFF);
        opl.WriteRegister(4, 0x21);
        Assert.Equal(0x00, opl.In8(0x388) & 0xE0); // aún no han pasado 80 µs
        clock.Ms += 0.1;
        Assert.Equal(0xC0, opl.In8(0x388) & 0xE0);
        Assert.Equal(0x06, opl.In8(0x388) & 0x06);  // firma de OPL2
        opl.WriteRegister(4, 0x60);
        opl.WriteRegister(4, 0x80);
        Assert.Equal(0x00, opl.In8(0x388) & 0xE0);
    }

    static Opl3 Sine440(Clock clock)
    {
        var opl = new Opl3(() => clock.Ms, opl3: false);
        opl.WriteRegister(0x20, 0x01); // modulador: mult 1
        opl.WriteRegister(0x40, 0x3F); // modulador en silencio
        opl.WriteRegister(0x23, 0x21); // portador: sostenido, mult 1
        opl.WriteRegister(0x43, 0x00); // a todo volumen
        opl.WriteRegister(0x63, 0xF4); // ataque instantáneo
        opl.WriteRegister(0x83, 0x08); // sostenido a 0 dB, relajación rápida
        opl.WriteRegister(0xA0, 580 & 0xFF);
        opl.WriteRegister(0xB0, 0x20 | (4 << 2) | (580 >> 8)); // nota activada, bloque 4
        return opl;
    }

    [Fact]
    public void Opl2_PlaysTheProgrammedFrequency_AndStopsAfterKeyOff()
    {
        var clock = new Clock();
        var opl = Sine440(clock);
        var buffer = new float[AudioMixer.SampleRate / 2];
        opl.Render(buffer, 0);
        Assert.True(Rms(buffer) > 0.1, $"RMS {Rms(buffer)}");
        Assert.InRange(Frequency(buffer), 425, 455);

        opl.WriteRegister(0xB0, (4 << 2) | (580 >> 8)); // nota desactivada
        Array.Clear(buffer);
        opl.Render(buffer, 500);
        Assert.True(opl.IsSilent);
        Assert.True(Rms(buffer.AsSpan(buffer.Length / 2)) < 0.001);
    }

    [Fact]
    public void Opl2_SineToneIsClean()
    {
        var clock = new Clock();
        var opl = Sine440(clock);
        var buffer = new float[AudioMixer.SampleRate];
        opl.Render(buffer, 0);
        double f = Frequency(buffer);
        double noise = NoiseRatio(buffer.AsSpan(4410), f);
        Assert.True(noise < 0.02, $"Ruido en la senoidal del OPL2 ({f:F1} Hz): {noise:P2}");
    }

    [Fact]
    public void Opl2_FmModulationAddsHarmonics()
    {
        var clock = new Clock();
        var pure = Sine440(clock);
        var fm = Sine440(clock);
        fm.WriteRegister(0x60, 0xF0); // envolvente del modulador: ataque instantáneo
        fm.WriteRegister(0x40, 0x00); // modulador audible: índice de modulación alto
        var a = new float[8192];
        var b = new float[8192];
        pure.Render(a, 0);
        fm.Render(b, 0);
        // Con modulación la onda cambia de forma: más cruces por cero que la senoidal pura
        Assert.True(Frequency(b) > Frequency(a) * 1.5, $"{Frequency(a)} → {Frequency(b)}");
    }

    #endregion

    #region Máquina: altavoz, AdLib y Sound Blaster

    [Fact]
    public void Speaker_PlaysPitChannel2Tone()
    {
        using var m = Execute(
            0xB0, 0xB6, 0xE6, 0x43,       // canal 2, modo 3
            0xB8, 0xA9, 0x04,             // 1193 → 1000 Hz
            0xE6, 0x42, 0x88, 0xE0, 0xE6, 0x42,
            0xE4, 0x61, 0x0C, 0x03, 0xE6, 0x61); // altavoz activado
        DrainAudio(m);
        m.Run(m.Scheduler.MsToTicks(200));
        var samples = DrainAudio(m);
        Assert.InRange(samples.Length, AudioMixer.SampleRate / 5 - 200, AudioMixer.SampleRate / 5 + 200);
        Assert.True(Rms(samples) > 0.05);
        Assert.InRange(Frequency(samples), 950, 1050);

        m.Io.Out8(0x61, (byte)(m.Io.In8(0x61) & 0xFC));
        m.Run(m.Scheduler.MsToTicks(300));
        samples = DrainAudio(m);
        Assert.True(Rms(samples.AsSpan(samples.Length / 2)) < 0.001);
    }

    /// <summary>Tono de 1.900 Hz con el canal 2: el aliasing de la onda cuadrada no debe ensuciar la señal.</summary>
    [Fact]
    public void Speaker_SquareToneIsClean()
    {
        using var m = Execute(
            0xB0, 0xB6, 0xE6, 0x43,
            0xB8, 0x74, 0x02,             // 628 → 1.900 Hz
            0xE6, 0x42, 0x88, 0xE0, 0xE6, 0x42,
            0xE4, 0x61, 0x0C, 0x03, 0xE6, 0x61);
        DrainAudio(m);
        m.Run(m.Scheduler.MsToTicks(500));
        var samples = DrainAudio(m);
        double noise = NoiseRatio(samples.AsSpan(4410), 1193181.8 / 628);
        Assert.True(noise < 0.01, $"Ruido/aliasing: {noise:P2} de la energía");
    }

    /// <summary>
    /// Sonido digitalizado por PWM del bit 1 del puerto 61h (como hacen muchos juegos con el altavoz): una senoidal de
    /// 440 Hz modulada a 16 kHz. Si los cambios se cuantizan a la muestra, aparece ruido en todo el espectro.
    /// </summary>
    [Fact]
    public void Speaker_PwmVoiceIsClean()
    {
        using var m = NewMachine();
        m.Io.Out8(0x61, (byte)(m.Io.In8(0x61) & 0xFC)); // puerta del canal 2 a 0: el altavoz sigue al bit 1
        DrainAudio(m);
        double carrierMs = 1.0 / 16; // 16 kHz
        double t0 = m.Scheduler.NowMs;
        for (int i = 0; i < 16000 / 2; i++) // 0,5 s
        {
            double duty = 0.5 + 0.4 * Math.Sin(2 * Math.PI * 440 * i / 16000.0);
            double start = t0 + i * carrierMs;
            RunUntilMs(m, start);
            m.Io.Out8(0x61, 0x02);
            RunUntilMs(m, start + duty * carrierMs);
            m.Io.Out8(0x61, 0x00);
        }
        var samples = DrainAudio(m);
        double noise = NoiseRatio(samples.AsSpan(4410), 440);
        Assert.True(noise < 0.05, $"Ruido en la voz PWM: {noise:P2} de la energía");
    }

    static void RunUntilMs(PcMachine m, double ms)
    {
        long target = (long)(ms * m.Scheduler.TicksPerMs);
        if (target > m.Scheduler.Now) m.Run(target - m.Scheduler.Now);
    }

    [Fact]
    public void Bell_BeepsThroughTheSpeaker()
    {
        using var m = Execute(0xB8, 0x07, 0x0E, 0xCD, 0x10); // INT 10h AH=0Eh, AL=07h
        m.Run(m.Scheduler.MsToTicks(50));
        var samples = DrainAudio(m);
        Assert.True(Rms(samples) > 0.05);
        m.Run(m.Scheduler.MsToTicks(400));
        samples = DrainAudio(m);
        Assert.True(Rms(samples.AsSpan(samples.Length / 2)) < 0.001); // se apaga solo
    }

    [Fact]
    public void AdLib_IsDetectedThroughPorts388hAnd228h()
    {
        using var m = NewMachine();
        foreach (ushort port in new ushort[] { 0x388, 0x228 })
        {
            void W(int reg, int value) { m.Io.Out8(port, (byte)reg); m.Io.Out8((ushort)(port + 1), (byte)value); }
            W(4, 0x60); W(4, 0x80);
            int before = m.Io.In8(port) & 0xE0;
            W(2, 0xFF); W(4, 0x21);
            m.Run(m.Scheduler.MsToTicks(1));
            int after = m.Io.In8(port) & 0xE0;
            W(4, 0x60); W(4, 0x80);
            Assert.Equal((0x00, 0xC0), (before, after));
        }
    }

    [Fact]
    public void SoundBlaster_ResetAndVersion()
    {
        using var m = NewMachine();
        var io = m.Io;
        io.Out8(0x226, 1);
        io.Out8(0x226, 0);
        Assert.True((io.In8(0x22E) & 0x80) != 0);
        Assert.Equal(0xAA, io.In8(0x22A));
        Assert.Equal(0, io.In8(0x22C) & 0x80); // listo para recibir órdenes
        io.Out8(0x22C, 0xE1);
        Assert.Equal((2, 1), (io.In8(0x22A), io.In8(0x22A)));
        io.Out8(0x22C, 0xE0);
        io.Out8(0x22C, 0x5A);
        Assert.Equal(0xA5, io.In8(0x22A));
    }

    /// <summary>Programa el DMA 1 para leer <paramref name="length"/> bytes desde 2000:0000.</summary>
    static void SetupDma(PcMachine m, int length, bool autoInit)
    {
        var io = m.Io;
        io.Out8(0x0A, 0x05);                         // enmascarar canal 1
        io.Out8(0x0C, 0);                            // biestable
        io.Out8(0x0B, (byte)(autoInit ? 0x59 : 0x49)); // lectura, canal 1
        io.Out8(0x02, 0x00); io.Out8(0x02, 0x00);    // dirección 0000h
        io.Out8(0x83, 0x02);                         // página 2 → 20000h
        io.Out8(0x03, (byte)(length - 1)); io.Out8(0x03, (byte)((length - 1) >> 8));
        io.Out8(0x0A, 0x01);                         // desenmascarar
    }

    static void Dsp(PcMachine m, params byte[] bytes)
    {
        foreach (byte b in bytes) m.Io.Out8(0x22C, b);
    }

    [Fact]
    public void SoundBlaster_SingleCycleDma_PlaysAndRaisesIrqAtTheEnd()
    {
        using var m = NewMachine();
        // 1000 muestras a 10 kHz = 100 ms de onda cuadrada de 500 Hz
        for (int i = 0; i < 1000; i++) m.Memory.Write8(0x20000u + (uint)i, (byte)(i / 10 % 2 == 0 ? 0xE0 : 0x20));
        SetupDma(m, 1000, autoInit: false);
        m.Io.Out8(0x226, 1); m.Io.Out8(0x226, 0); m.Io.In8(0x22A);
        DrainAudio(m);
        Dsp(m, 0xD1, 0x40, 156, 0x14, (byte)(999 & 0xFF), (byte)(999 >> 8)); // altavoz, 10 kHz, 1000 bytes

        m.Run(m.Scheduler.MsToTicks(60));
        var sb = m.SoundBlaster!;
        Assert.False(sb.IrqPending);
        Assert.InRange(m.Dma.Remaining(1), 300, 500); // el contador del DMA avanza con la reproducción

        m.Run(m.Scheduler.MsToTicks(60));
        Assert.True(sb.IrqPending);
        Assert.False(sb.Playing);
        var samples = DrainAudio(m);
        Assert.InRange(Frequency(samples.AsSpan(0, AudioMixer.SampleRate / 10)), 450, 550);

        m.Io.In8(0x22E); // reconocer la IRQ
        Assert.False(sb.IrqPending);
    }

    [Fact]
    public void SoundBlaster_AutoInitDma_RepeatsBlocksUntilExit()
    {
        using var m = NewMachine();
        for (int i = 0; i < 2000; i++) m.Memory.Write8(0x20000u + (uint)i, (byte)(i % 20 < 10 ? 0xC0 : 0x40));
        SetupDma(m, 2000, autoInit: true);
        m.Io.Out8(0x226, 1); m.Io.Out8(0x226, 0); m.Io.In8(0x22A);
        Dsp(m, 0xD1, 0x40, 156, 0x48, (byte)(999 & 0xFF), (byte)(999 >> 8), 0x1C); // bloques de 1000 (medio búfer)

        int irqs = 0;
        for (int t = 0; t < 450; t += 5)
        {
            m.Run(m.Scheduler.MsToTicks(5));
            if (m.SoundBlaster!.IrqPending) { irqs++; m.Io.In8(0x22E); }
        }
        Assert.Equal(4, irqs); // un bloque cada 100 ms
        Assert.True(m.SoundBlaster!.Playing);

        Dsp(m, 0xDA); // salir del modo autoinicializado al final del bloque
        m.Run(m.Scheduler.MsToTicks(150));
        Assert.False(m.SoundBlaster.Playing);
    }

    #endregion

    #region Gravis Ultrasound

    static PcMachine NewGusMachine()
    {
        var m = new PcMachine(new MachineOptions { Cpu = CpuModel.I80386, CyclesPerMs = 5_000, SoundBlaster = false, Gus = true });
        m.Run(m.Scheduler.MsToTicks(300));
        return m;
    }

    static void Gf1(PcMachine m, int reg, int value16)
    {
        m.Io.Out8(0x343, (byte)reg);
        m.Io.Out8(0x344, (byte)value16);
        m.Io.Out8(0x345, (byte)(value16 >> 8));
    }

    static void Gf1Byte(PcMachine m, int reg, int value)
    {
        m.Io.Out8(0x343, (byte)reg);
        m.Io.Out8(0x345, (byte)value);
    }

    static int Gf1Read(PcMachine m, int reg)
    {
        m.Io.Out8(0x343, (byte)reg);
        return m.Io.In8(0x345);
    }

    static void PokeDram(PcMachine m, int address, byte value)
    {
        Gf1(m, 0x43, address & 0xFFFF);
        Gf1Byte(m, 0x44, address >> 16);
        m.Io.Out8(0x347, value);
    }

    static int PeekDram(PcMachine m, int address)
    {
        Gf1(m, 0x43, address & 0xFFFF);
        Gf1Byte(m, 0x44, address >> 16);
        return m.Io.In8(0x347);
    }

    /// <summary>Voz 0: muestras de 8 bits de <paramref name="start"/> a <paramref name="end"/>, a una muestra por trama.</summary>
    static void SetupVoice(PcMachine m, int start, int end, int control)
    {
        m.Io.Out8(0x342, 0);
        Gf1Byte(m, 0x00, 0x03);                                   // parada mientras se programa
        Gf1(m, 0x01, 1024);                                       // Fc: (1024 >> 1) / 512 = 1 muestra por trama
        Gf1(m, 0x02, start >> 7); Gf1(m, 0x03, (start & 0x7F) << 9);
        Gf1(m, 0x04, end >> 7); Gf1(m, 0x05, (end & 0x7F) << 9);
        Gf1(m, 0x0A, start >> 7); Gf1(m, 0x0B, (start & 0x7F) << 9);
        Gf1(m, 0x09, 0xF000);                                     // volumen casi máximo
        Gf1Byte(m, 0x0C, 7);
        Gf1Byte(m, 0x0D, 0x03);                                   // sin rampa
        Gf1Byte(m, 0x00, control);
    }

    [Fact]
    public void Gus_DramIsReadableAndWritableThroughThePorts_ForDetection()
    {
        using var m = NewGusMachine();
        Gf1Byte(m, 0x4C, 0); // reset
        Gf1Byte(m, 0x4C, 1);
        // Así detectan los programas la memoria: escriben en cada banco de 256 KB y releen
        PokeDram(m, 0x00000, 0xAA);
        PokeDram(m, 0x40000, 0x55);
        PokeDram(m, 0xC0000, 0x33);
        Assert.Equal((0xAA, 0x55, 0x33), (PeekDram(m, 0), PeekDram(m, 0x40000), PeekDram(m, 0xC0000)));
        Gf1Byte(m, 0x0E, 13);
        Assert.Equal(0xCD, Gf1Read(m, 0x8E)); // 14 voces activas
    }

    [Fact]
    public void Gus_DmaUploadsSamplesToDram_AndRaisesTheDmaIrq()
    {
        using var m = NewGusMachine();
        for (int i = 0; i < 1000; i++) m.Memory.Write8(0x20000u + (uint)i, (byte)(i & 0xFF));
        // DMA 3 en lectura desde 2000:0000
        var io = m.Io;
        io.Out8(0x0A, 0x07); io.Out8(0x0C, 0); io.Out8(0x0B, 0x4B);
        io.Out8(0x06, 0); io.Out8(0x06, 0); io.Out8(0x82, 0x02);
        io.Out8(0x07, (byte)(999 & 0xFF)); io.Out8(0x07, (byte)(999 >> 8));
        io.Out8(0x0A, 0x03);

        Gf1Byte(m, 0x4C, 0);
        Gf1Byte(m, 0x4C, 0x07); // en marcha, DAC e IRQ maestra
        Gf1(m, 0x42, 0x1000 >> 4); // destino 1000h en la DRAM
        Gf1Byte(m, 0x41, 0x01 | 0x20 | 0x80); // empezar, IRQ al final, invertir el bit alto (sin signo → con signo)
        m.Run(m.Scheduler.MsToTicks(10));

        var gus = m.Gus!;
        Assert.Equal(0x80, gus.Dram[0x1000]);
        Assert.Equal(0x80 ^ (999 & 0xFF), gus.Dram[0x1000 + 999]);
        Assert.True(gus.IrqPending);
        Assert.Equal(0x80, m.Io.In8(0x246) & 0x80);
        Assert.NotEqual(0, Gf1Read(m, 0x41) & 0x40); // leer el registro 41h reconoce la IRQ
        Assert.False(gus.IrqPending);
    }

    [Fact]
    public void Gus_LoopingVoicePlaysAtTheProgrammedPitch()
    {
        using var m = NewGusMachine();
        Gf1Byte(m, 0x4C, 0);
        Gf1Byte(m, 0x4C, 0x03);
        // Onda cuadrada de 100 muestras: con 14 voces (44,1 kHz) y una muestra por trama suena a 441 Hz
        for (int i = 0; i < 1000; i++) PokeDram(m, i, (byte)(i % 100 < 50 ? 0x60 : 0xA0));
        DrainAudio(m);
        SetupVoice(m, 0, 1000, 0x08); // en marcha, en bucle
        m.Run(m.Scheduler.MsToTicks(200));
        var samples = DrainAudio(m);
        Assert.True(Rms(samples) > 0.1, $"RMS {Rms(samples)}");
        Assert.InRange(Frequency(samples), 420, 460);
    }

    [Fact]
    public void Gus_VoiceStopsAtTheEnd_AndReportsWhichVoiceRaisedTheIrq()
    {
        using var m = NewGusMachine();
        Gf1Byte(m, 0x4C, 0);
        Gf1Byte(m, 0x4C, 0x07);
        for (int i = 0; i < 4410; i++) PokeDram(m, i, (byte)(i % 20 < 10 ? 0x60 : 0xA0));
        SetupVoice(m, 0, 4410, 0x20); // sin bucle, IRQ al final de la onda (100 ms)
        m.Run(m.Scheduler.MsToTicks(50));
        Assert.False(m.Gus!.IrqPending);
        m.Run(m.Scheduler.MsToTicks(80));
        Assert.True(m.Gus.IrqPending);
        Assert.Equal(0x20, m.Io.In8(0x246) & 0x20);
        Assert.Equal(0x40, Gf1Read(m, 0x8F) & 0xDF); // voz 0, IRQ de onda (bit 7 a 0), no de rampa (bit 6 a 1)
        Assert.False(m.Gus.IrqPending);
        m.Io.Out8(0x342, 0);
        Assert.NotEqual(0, Gf1Read(m, 0x80) & 0x01); // la voz se ha parado
    }

    [Fact]
    public void Gus_UltrasndVariableIsRecognisedAsOurs()
    {
        Assert.Equal("SET ULTRASND=240,3,3,5,5", Emu.Machine.Dos.AutoexecPatcher.UltrasndLine(0x240, 5, 3));
        Assert.Equal("SET ULTRASND=220,1,1,11,11", Emu.Machine.Dos.AutoexecPatcher.UltrasndLine(0x220, 11, 1));
    }

    #endregion

    #region Ratón

    [Fact]
    public void Mouse_ResetReportsDriverAndHostPosition()
    {
        using var m = NewMachine();
        Load(m,
            0xB8, 0x00, 0x00, 0xCD, 0x33,       // reset
            0xA3, 0x00, 0x06,                   // [600h] = AX
            0x89, 0x1E, 0x02, 0x06);            // [602h] = BX
        Assert.True(RunUntilFinished(m));
        Assert.Equal(0xFFFF, m.Memory.Read16(0x600));
        Assert.Equal(3, m.Memory.Read16(0x602));

        m.HostMouse.MoveTo(0.25, 0.5);
        m.HostMouse.SetButton(Emu.Machine.Input.HostMouse.Left, true);
        m.Run(m.Scheduler.MsToTicks(20));
        Load(m,
            0xB8, 0x03, 0x00, 0xCD, 0x33,       // posición y botones
            0x89, 0x1E, 0x00, 0x06, 0x89, 0x0E, 0x02, 0x06, 0x89, 0x16, 0x04, 0x06,
            0xB8, 0x05, 0x00, 0x31, 0xDB, 0xCD, 0x33, // pulsaciones del botón izquierdo
            0x89, 0x1E, 0x06, 0x06);
        Assert.True(RunUntilFinished(m));
        Assert.Equal(1, m.Memory.Read16(0x600));   // izquierdo pulsado
        Assert.Equal(160, m.Memory.Read16(0x602)); // 640 × 0,25
        Assert.Equal(100, m.Memory.Read16(0x604)); // 200 × 0,5
        Assert.Equal(1, m.Memory.Read16(0x606));   // una pulsación
    }

    [Fact]
    public void Mouse_EventHandlerIsCalledOnClick()
    {
        using var m = NewMachine();
        Load(m,
            0xB8, 0x00, 0x00, 0xCD, 0x33,       // reset
            0xB8, 0x0C, 0x00, 0xB9, 0x02, 0x00, // AX=0Ch, CX=2 (pulsación izquierda)
            0x0E, 0x07, 0xBA, 0x00, 0x01,       // ES:DX = 1000:0100
            0xCD, 0x33,
            0xFB,                               // sti
            0x2E, 0x80, 0x3E, 0x04, 0x02, 0x00, // bucle: cmp byte cs:[204h],0
            0x74, 0xF8);                        // je bucle
        // Rutina en 1000:0100: guarda AX y CX en cs:200h/202h, marca cs:204h y vuelve con RETF
        byte[] handler = [0x2E, 0xA3, 0x00, 0x02, 0x2E, 0x89, 0x0E, 0x02, 0x02, 0x2E, 0xC6, 0x06, 0x04, 0x02, 0x01, 0xCB];
        for (int i = 0; i < handler.Length; i++) m.Memory.Write8(CodeBase + 0x100 + (uint)i, handler[i]);

        Assert.False(RunUntilFinished(m, 50)); // espera al clic
        m.HostMouse.MoveTo(0.5, 0.5);
        m.HostMouse.SetButton(Emu.Machine.Input.HostMouse.Left, true);
        Assert.True(RunUntilFinished(m, 200), "La rutina del ratón no se llamó");
        Assert.Equal(0x02, m.Memory.Read16(CodeBase + 0x200));
        Assert.Equal(320, m.Memory.Read16(CodeBase + 0x202));
        Assert.Equal(0x7000, (int)m.Cpu.SP); // la pila queda equilibrada tras la IRQ y el RETF
    }

    [Fact]
    public void Mouse_TextCursorIsDrawnByTheRenderer()
    {
        using var m = NewMachine();
        Load(m, 0xB8, 0x00, 0x00, 0xCD, 0x33, 0xB8, 0x01, 0x00, 0xCD, 0x33); // reset + mostrar
        Assert.True(RunUntilFinished(m));
        var r = new ScreenRenderer();
        r.Render(m, blinkOn: true, cursorOn: false);
        // Centro de 640×200 → celda (40, 12): espacio 07h → 70h (fondo gris claro)
        Assert.Equal(0xFFAAAAAAu, r.Pixels[(12 * 16 + 8) * r.Width + 40 * 9 + 4]);
        Assert.Equal(0xFF000000u, r.Pixels[(12 * 16 + 8) * r.Width + 41 * 9 + 4]);
    }

    #endregion

    #region Configuración de las tarjetas

    [Fact]
    public void SoundBlaster_AnswersOnConfiguredPortAndIrq()
    {
        using var m = new PcMachine(new MachineOptions { BlasterPort = 0x240, BlasterIrq = 5, BlasterDma = 3 });
        var io = m.Io;
        io.Out8(0x246, 1);
        io.Out8(0x246, 0);
        Assert.Equal(0xAA, io.In8(0x24A));     // reset del DSP correcto
        Assert.Equal(0xFF, io.In8(0x22A));     // en 220h ya no hay nada
        Assert.NotEqual(0xFF, io.In8(0x248));  // el OPL2 también en base+8

        io.Out8(0x21, 0x00);                   // PIC sin máscaras
        io.Out8(0x24C, 0xF2);                  // DSP: lanzar la IRQ
        io.Out8(0x20, 0x0A);                   // OCW3: leer IRR
        Assert.Equal(0x20, io.In8(0x20) & 0x20);
    }

    [Fact]
    public void Adlib_AndMpu401_CanBeRemoved()
    {
        using var m = new PcMachine(new MachineOptions { Adlib = false, Mpu401 = false });
        Assert.Equal(0xFF, m.Io.In8(0x388));
        Assert.Equal(0xFF, m.Io.In8(0x228)); // la Sound Blaster tampoco tiene FM
        Assert.Equal(0xFF, m.Io.In8(0x331));
    }

    #endregion

    #region OPL3

    [Fact]
    public void Opl3_IsDetectedByItsStatusBits()
    {
        var clock = new Clock();
        var opl = new Opl3(() => clock.Ms);
        opl.WriteRegister(2, 0xFF);
        opl.WriteRegister(4, 0x21);
        clock.Ms += 0.1;
        Assert.Equal(0xC0, opl.In8(0x388)); // temporizador desbordado y bits 1-2 a cero: OPL3
    }

    /// <summary>Canal de 2 operadores con un seno puro en el banco indicado, con los bits de salida de C0h.</summary>
    static void SineOnChannel(Opl3 opl, int bank, int fnum, byte outputs, int block = 4)
    {
        int b = bank << 8;
        opl.WriteRegister(b + 0x20, 0x01); opl.WriteRegister(b + 0x40, 0x3F);
        opl.WriteRegister(b + 0x23, 0x21); opl.WriteRegister(b + 0x43, 0x00);
        opl.WriteRegister(b + 0x63, 0xF4); opl.WriteRegister(b + 0x83, 0x08);
        opl.WriteRegister(b + 0xC0, outputs);
        opl.WriteRegister(b + 0xA0, (byte)fnum);
        opl.WriteRegister(b + 0xB0, (byte)(0x20 | (block << 2) | (fnum >> 8)));
    }

    static (float[] Left, float[] Right) RenderStereo(Opl3 opl, int samples)
    {
        var left = new float[samples];
        var right = new float[samples];
        opl.RenderStereo(left, right, 0);
        return (left, right);
    }

    [Fact]
    public void Opl3_SecondBankAndStereoOutputs()
    {
        var clock = new Clock();
        var opl = new Opl3(() => clock.Ms);
        opl.Out8(0x38A, 0x05);
        opl.Out8(0x38B, 0x01);                   // NEW: modo OPL3
        SineOnChannel(opl, 0, 580, 0x10);        // 440 Hz solo a la izquierda
        opl.Out8(0x38A, 0xA0);                   // el segundo banco también por los puertos
        opl.Out8(0x38B, 0x00);
        SineOnChannel(opl, 1, 580, 0x20, block: 5); // 880 Hz solo a la derecha, en el canal 9
        var (left, right) = RenderStereo(opl, AudioMixer.SampleRate / 4);
        Assert.InRange(Frequency(left), 430, 450);
        Assert.InRange(Frequency(right), 860, 900);
    }

    [Fact]
    public void Opl3_WithoutNewBitEverythingGoesToBothSides()
    {
        var clock = new Clock();
        var opl = new Opl3(() => clock.Ms);
        SineOnChannel(opl, 0, 580, 0x00);        // sin bits de salida: en modo OPL2 da igual
        var (left, right) = RenderStereo(opl, 8192);
        Assert.True(Rms(left) > 0.05);
        Assert.Equal(left, right);
    }

    [Fact]
    public void Opl3_FourOperatorChannelUsesTheFirstChannelsFrequency()
    {
        var clock = new Clock();
        var opl = new Opl3(() => clock.Ms);
        opl.WriteRegister(0x105, 0x01);
        opl.WriteRegister(0x104, 0x01);          // canales 0 y 3 → un canal de 4 operadores
        foreach (int slot in new[] { 0x00, 0x03, 0x08 }) opl.WriteRegister(0x40 + slot, 0x3F); // operadores 1-3 callados
        opl.WriteRegister(0x2B, 0x21); opl.WriteRegister(0x4B, 0x00); // operador 4 (canal 3, ranura 0Bh)
        opl.WriteRegister(0x6B, 0xF4); opl.WriteRegister(0x8B, 0x08);
        opl.WriteRegister(0xC0, 0x31);           // izquierda y derecha; conexión 1
        opl.WriteRegister(0xC3, 0x01);           // conexión 1: el operador 4 sale directo
        opl.WriteRegister(0xA0, 580 & 0xFF);
        opl.WriteRegister(0xB0, 0x20 | (4 << 2) | (580 >> 8)); // la nota solo se da en el canal 0
        var (left, _) = RenderStereo(opl, AudioMixer.SampleRate / 4);
        Assert.InRange(Frequency(left), 430, 450);
    }

    #endregion

    #region Sound Blaster Pro y 16

    static PcMachine BlasterMachine(SoundBlasterModel model)
    {
        var m = new PcMachine(new MachineOptions { Cpu = CpuModel.I80386, CyclesPerMs = 5_000, BlasterModel = model });
        m.Run(m.Scheduler.MsToTicks(300)); // POST
        m.Io.Out8(0x226, 1);
        m.Io.Out8(0x226, 0);
        m.Io.In8(0x22A);
        return m;
    }

    static (float Left, float Right) DrainStereoMean(PcMachine m)
    {
        m.Mixer.Sync();
        var data = new float[m.Mixer.Output.Count * 2];
        int frames = m.Mixer.Output.Read(data);
        double l = 0, r = 0;
        for (int i = frames / 4; i < frames * 3 / 4; i++) // el centro: sin el ataque del filtro
        {
            l += data[i * 2];
            r += data[i * 2 + 1];
        }
        int n = frames * 3 / 4 - frames / 4;
        return ((float)(l / n), (float)(r / n));
    }

    static byte Mixer(PcMachine m, byte index)
    {
        m.Io.Out8(0x224, index);
        return m.Io.In8(0x225);
    }

    [Theory]
    [InlineData(SoundBlasterModel.Sb2, 2, 1)]
    [InlineData(SoundBlasterModel.SbPro2, 3, 2)]
    [InlineData(SoundBlasterModel.Sb16, 4, 5)]
    public void SoundBlaster_ModelReportsItsDspVersion(SoundBlasterModel model, int major, int minor)
    {
        using var m = BlasterMachine(model);
        Dsp(m, 0xE1);
        Assert.Equal((major, minor), (m.Io.In8(0x22A), m.Io.In8(0x22A)));
    }

    [Fact]
    public void SoundBlaster16_PlaysSigned16BitStereoOnTheHighDma()
    {
        using var m = BlasterMachine(SoundBlasterModel.Sb16);
        var io = m.Io;
        Assert.Equal(0x04, Mixer(m, 0x80));      // IRQ 7
        Assert.Equal(0x22, Mixer(m, 0x81));      // DMA 1 y 5

        // 2000 tramas en 30000h: izquierda +0,5, derecha -0,5
        for (int i = 0; i < 2000; i++)
        {
            m.Memory.Write8(0x30000u + (uint)i * 4, 0x00); m.Memory.Write8(0x30001u + (uint)i * 4, 0x40);
            m.Memory.Write8(0x30002u + (uint)i * 4, 0x00); m.Memory.Write8(0x30003u + (uint)i * 4, 0xC0);
        }
        io.Out8(0xD4, 0x05);                     // enmascarar el canal 5
        io.Out8(0xD8, 0);
        io.Out8(0xD6, 0x49);                     // lectura, un ciclo, canal 5
        io.Out8(0xC4, 0x00); io.Out8(0xC4, 0x80); // palabra 8000h de la página 2 → 30000h
        io.Out8(0x8B, 0x02);
        io.Out8(0xC6, (byte)(3999 & 0xFF)); io.Out8(0xC6, (byte)(3999 >> 8));
        io.Out8(0xD4, 0x01);                     // desenmascarar
        m.Mixer.Sync();
        m.Mixer.Output.Clear();
        Dsp(m, 0x41, 0xAC, 0x44);                // 44100 Hz
        Dsp(m, 0xB0, 0x30, (byte)(3999 & 0xFF), (byte)(3999 >> 8)); // 16 bits, con signo, estéreo, 4000 muestras

        m.Run(m.Scheduler.MsToTicks(30));
        var (left, right) = DrainStereoMean(m);
        Assert.InRange(left, 0.2f, 0.4f);
        Assert.InRange(right, -0.4f, -0.2f);
        Assert.False(m.SoundBlaster!.IrqPending);

        m.Run(m.Scheduler.MsToTicks(30));
        Assert.True(m.SoundBlaster.IrqPending);
        Assert.Equal(0x02, Mixer(m, 0x82));      // pendiente la IRQ de 16 bits
        io.In8(0x22E);                           // la de 8 bits no la reconoce
        Assert.True(m.SoundBlaster.IrqPending);
        io.In8(0x22F);
        Assert.False(m.SoundBlaster.IrqPending);
    }

    [Fact]
    public void SoundBlaster16_MasterVolumeCanMuteOneSide()
    {
        using var m = BlasterMachine(SoundBlasterModel.Sb16);
        m.Io.Out8(0x224, 0x30);
        m.Io.Out8(0x225, 0x00);                  // maestro izquierdo a cero
        Assert.Equal(0x00, Mixer(m, 0x30));
        Assert.Equal(0, Mixer(m, 0x22) >> 4);    // el registro de la Pro lo refleja (nibble izquierdo a cero)
        for (int i = 0; i < 4000; i++) m.Memory.Write8(0x20000u + (uint)i, 0xE0);
        SetupDma(m, 4000, autoInit: false);
        m.Mixer.Sync();
        m.Mixer.Output.Clear();
        Dsp(m, 0x41, 0x56, 0x22, 0xC0, 0x00, (byte)(3999 & 0xFF), (byte)(3999 >> 8)); // 22050 Hz, 8 bits mono
        m.Run(m.Scheduler.MsToTicks(60));
        var (left, right) = DrainStereoMean(m);
        Assert.Equal(0, left, 3);
        Assert.InRange(right, 0.3f, 0.6f);
    }

    [Fact]
    public void SoundBlasterPro_PlaysInterleaved8BitStereo()
    {
        using var m = BlasterMachine(SoundBlasterModel.SbPro2);
        m.Io.Out8(0x224, 0x0E);
        m.Io.Out8(0x225, 0x02);                  // estéreo
        for (int i = 0; i < 2000; i++) m.Memory.Write8(0x20000u + (uint)i, (byte)(i % 2 == 0 ? 0xE0 : 0x20));
        SetupDma(m, 2000, autoInit: false);
        m.Mixer.Sync();
        m.Mixer.Output.Clear();
        Dsp(m, 0xD1, 0x40, 211, 0x14, (byte)(1999 & 0xFF), (byte)(1999 >> 8)); // 22 kHz entre los dos canales
        m.Run(m.Scheduler.MsToTicks(60));
        Assert.True(m.SoundBlaster!.Stereo);
        var (left, right) = DrainStereoMean(m);
        Assert.InRange(left, 0.3f, 0.6f);
        Assert.InRange(right, -0.6f, -0.3f);
        m.Run(m.Scheduler.MsToTicks(60));        // 1000 tramas a 11,1 kHz: 90 ms
        Assert.True(m.SoundBlaster.IrqPending);
    }

    #endregion
}
