using Emu.HostFs;
using Emu.Machine;
using Emu.Machine.Snapshots;
using static Emu.Tests.TestPrograms;

namespace Emu.Tests;

/// <summary>Hojas .cue y pistas de audio del CD-ROM, con las órdenes del controlador que usan los juegos.</summary>
public sealed class CdAudioTests : IDisposable
{
    const uint Request = 0x900, Block = 0x940;
    readonly string _dir = Directory.CreateTempSubdirectory("emu-cue").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>Pista de audio con una muestra constante por canal.</summary>
    static byte[] Tone(int sectors, short left, short right)
    {
        var data = new byte[sectors * 2352];
        for (int i = 0; i < data.Length; i += 4)
        {
            BitConverter.TryWriteBytes(data.AsSpan(i), left);
            BitConverter.TryWriteBytes(data.AsSpan(i + 2), right);
        }
        return data;
    }

    /// <summary>Una pista de datos (la ISO) y dos de audio; la 3 lleva 10 sectores de INDEX 00.</summary>
    (string Cue, int DataSectors) MixedDisc()
    {
        string iso = Path.Combine(_dir, "datos.iso");
        IsoBuilder.Write(iso, "MUSICA", new Dictionary<string, byte[]> { ["LEEME.TXT"] = "hola"u8.ToArray() });
        var data = File.ReadAllBytes(iso);
        int sectors = data.Length / 2048;
        var raw = new byte[sectors * 2352];
        for (int s = 0; s < sectors; s++)
        {
            raw.AsSpan(s * 2352 + 1, 10).Fill(0xFF);
            raw[s * 2352 + 15] = 1;
            data.AsSpan(s * 2048, 2048).CopyTo(raw.AsSpan(s * 2352 + 16));
        }
        File.WriteAllBytes(Path.Combine(_dir, "juego.bin"), [.. raw, .. Tone(75, 8000, 4000), .. Tone(10, 0, 0), .. Tone(40, -6000, -6000)]);
        string cue = Path.Combine(_dir, "juego.cue");
        File.WriteAllText(cue, $"""
            REM hecho a mano
            FILE "C:\otro equipo\juego.bin" BINARY
              TRACK 01 MODE1/2352
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                INDEX 01 {Msf(sectors)}
              TRACK 03 AUDIO
                TITLE "Nivel 1"
                INDEX 00 {Msf(sectors + 75)}
                INDEX 01 {Msf(sectors + 85)}
            """);
        return (cue, sectors);
    }

    static string Msf(int frames) => $"{frames / 4500:00}:{frames / 75 % 60:00}:{frames % 75:00}";

    [Fact]
    public void Cue_DescribesTracksAndKeepsTheDataReadable()
    {
        var (cue, data) = MixedDisc();
        using var image = Iso9660Image.Open(cue);
        Assert.Equal("MUSICA", image.VolumeLabel);
        Assert.Equal((uint)data + 125, image.TotalSectors);
        Assert.Equal(new CdTrack(1, false, 0, (uint)data), image.Tracks[0]);
        Assert.Equal(new CdTrack(2, true, (uint)data, (uint)data + 75), image.Tracks[1]);
        Assert.Equal(new CdTrack(3, true, (uint)data + 85, (uint)data + 125), image.Tracks[2]);
        var sector = new byte[2352];
        Assert.True(image.ReadAudio((uint)data, sector));
        Assert.Equal(8000, BitConverter.ToInt16(sector));
        Assert.False(image.ReadAudio(0, sector));                 // es de datos
        Assert.False(image.ReadSector((uint)data, sector));       // es de audio
        Assert.False(image.ReadAudio(image.TotalSectors, sector)); // fuera del disco

        // El .bin con su .cue al lado se abre por la .cue
        using var bin = Iso9660Image.Open(Path.ChangeExtension(cue, ".bin"));
        Assert.Equal(3, bin.Tracks.Count);
    }

    [Fact]
    public void Cue_WithSeveralFiles_PregapAndWav()
    {
        IsoBuilder.Write(Path.Combine(_dir, "datos.iso"), "VARIOS", new Dictionary<string, byte[]> { ["A.TXT"] = "a"u8.ToArray() });
        uint data = (uint)(new FileInfo(Path.Combine(_dir, "datos.iso")).Length / 2048);
        using (var w = new BinaryWriter(File.Create(Path.Combine(_dir, "pista 2.wav"))))
        {
            var pcm = Tone(20, 1234, 0);
            w.Write("RIFF"u8); w.Write(36 + pcm.Length); w.Write("WAVEfmt "u8); w.Write(16);
            w.Write((short)1); w.Write((short)2); w.Write(44_100); w.Write(176_400); w.Write((short)4); w.Write((short)16);
            w.Write("data"u8); w.Write(pcm.Length); w.Write(pcm);
        }
        File.WriteAllBytes(Path.Combine(_dir, "pista3.bin"), Tone(5, 0x0102, 0x0304));
        string cue = Path.Combine(_dir, "varios.cue");
        File.WriteAllText(cue, """
            FILE "datos.iso" BINARY
            TRACK 01 MODE1/2048
            INDEX 01 00:00:00
            FILE "pista 2.wav" WAVE
            TRACK 02 AUDIO
            PREGAP 00:02:00
            INDEX 01 00:00:00
            FILE pista3.bin MOTOROLA
            TRACK 03 AUDIO
            INDEX 01 00:00:00
            """);
        using var image = Iso9660Image.Open(cue);
        Assert.Equal([0u, data + 150, data + 170], image.Tracks.Select(t => t.Start));
        Assert.Equal(data + 175, image.TotalSectors);
        var sector = new byte[2352];
        Assert.False(image.ReadAudio(data + 10, sector)); // el hueco no está en ningún fichero
        Assert.True(image.ReadAudio(data + 150, sector));
        Assert.Equal(1234, BitConverter.ToInt16(sector));
        Assert.True(image.ReadAudio(data + 170, sector));
        Assert.Equal([0x01, 0x02, 0x03, 0x04], sector[..4]); // MOTOROLA: bytes cambiados de orden
    }

    [Fact]
    public void Cue_WithUnsupportedFormat_IsRejected()
    {
        File.WriteAllBytes(Path.Combine(_dir, "a.mp3"), [0]);
        string cue = Path.Combine(_dir, "a.cue");
        File.WriteAllText(cue, "FILE a.mp3 MP3\nTRACK 01 AUDIO\nINDEX 01 00:00:00\n");
        Assert.Contains("MP3", Assert.Throws<InvalidDataException>(() => Iso9660Image.Open(cue)).Message);
        File.WriteAllText(cue, "FILE noesta.bin BINARY\nTRACK 01 AUDIO\nINDEX 01 00:00:00\n");
        Assert.ThrowsAny<IOException>(() => Iso9660Image.Open(cue));
    }

    [Fact]
    public void Cue_WithAnsiNamesOrBadTracks()
    {
        File.WriteAllBytes(Path.Combine(_dir, "Canción.bin"), Tone(5, 1, 1));
        string cue = Path.Combine(_dir, "a.cue");
        File.WriteAllText(cue, "FILE \"Canción.bin\" BINARY\nTRACK 01 AUDIO\nINDEX 01 00:00:00\n", System.Text.Encoding.Latin1);
        using (var image = Iso9660Image.Open(cue)) Assert.Equal(5u, image.TotalSectors);
        File.WriteAllText(cue, "FILE \"Canción.bin\" BINARY\nTRACK AA AUDIO\nINDEX 01 00:00:00\n");
        Assert.Throws<InvalidDataException>(() => Iso9660Image.Open(cue));
    }

    [Fact]
    public void Bin_WithAUselessCue_IsOpenedAlone_AndBadImagesAreNotLeftOpen()
    {
        var (cue, _) = MixedDisc();
        File.WriteAllText(cue, "FILE otro.bin BINARY\nTRACK 01 MODE1/2352\nINDEX 01 00:00:00\n");
        using (var bin = Iso9660Image.Open(Path.ChangeExtension(cue, ".bin"))) Assert.Equal("MUSICA", bin.VolumeLabel);

        string bad = Path.Combine(_dir, "malo.iso");
        File.WriteAllBytes(bad, new byte[40 * 2048]);
        Assert.Throws<InvalidDataException>(() => Iso9660Image.Open(bad));
        File.Delete(bad); // fallaría si siguiera abierto
    }

    [Fact]
    public void MissingTrackFile_IsSilence_AndCpuResetKeepsTheMusic()
    {
        File.WriteAllBytes(Path.Combine(_dir, "1.bin"), Tone(75, 8000, 8000));
        File.WriteAllBytes(Path.Combine(_dir, "2.bin"), Tone(75, 8000, 8000));
        string cue = Path.Combine(_dir, "a.cue");
        File.WriteAllText(cue, "FILE 1.bin BINARY\nTRACK 01 AUDIO\nINDEX 01 00:00:00\nFILE 2.bin BINARY\nTRACK 02 AUDIO\nINDEX 01 00:00:00\n");
        using var m = MachineWithCd(cue);
        File.Delete(Path.Combine(_dir, "2.bin"));
        Assert.Equal(0x0300, Send(m, 0x84, 0, 75, 75));
        DrainAudio(m);
        RunMs(m, 50);
        Assert.All(DrainAudio(m), v => Assert.Equal(0, v));

        // Vuelta al modo real reiniciando la CPU (código 0Ah en la CMOS): la música sigue; un reinicio de verdad la para
        Assert.Equal(0x0300, Send(m, 0x84, 0, 0, 75));
        m.Cmos.Write(0x0F, 0x0A);
        m.Memory.Write32(0x467, 0x1000_0000);
        m.Io.Out8(0x64, 0xFE);
        RunMs(m, 50);
        Assert.True(m.CdAudio.IsPlaying);
        m.WarmReset();
        RunMs(m, 50);
        Assert.False(m.CdAudio.IsPlaying);
    }

    static PcMachine MachineWithCd(string cue)
    {
        var m = new PcMachine(new MachineOptions
        {
            CyclesPerMs = 5_000, HostDrives = new List<HostDrive> { HostDrive.CdRom('R', Iso9660Image.Open(cue)) },
        });
        m.Run(m.Scheduler.MsToTicks(300));
        return m;
    }

    /// <summary>Manda una petición al controlador MSCD001 de la ROM y devuelve la palabra de estado.</summary>
    static ushort Send(PcMachine m, byte command, byte addressing = 0, uint at14 = 0, uint at18 = 0)
    {
        uint header = 0xF0000;
        while (!"MSCD001 "u8.ToArray().Select((b, i) => m.Memory.Read8(header + 10 + (uint)i) == b).All(x => x)) header++;
        ushort strategy = m.Memory.Read16(header + 6), interrupt = m.Memory.Read16(header + 8);
        m.Memory.Write8(Request + 2, command);
        m.Memory.Write16(Request + 3, 0);
        m.Memory.Write8(Request + 13, addressing);
        m.Memory.Write32(Request + 14, at14);
        m.Memory.Write32(Request + 18, at18);
        Load(m, 0xBB, 0x00, 0x09,                                                    // mov bx,900h (ES = 0)
            0x9A, (byte)strategy, (byte)(strategy >> 8), 0x00, 0xF0,
            0x9A, (byte)interrupt, (byte)(interrupt >> 8), 0x00, 0xF0);
        Assert.True(RunUntilFinished(m));
        return m.Memory.Read16(Request + 3);
    }

    static ushort Ioctl(PcMachine m, byte function, params byte[] data)
    {
        m.Memory.Write8(Block, function);
        for (uint i = 0; i < 16; i++) m.Memory.Write8(Block + 1 + i, i < data.Length ? data[i] : (byte)0);
        return Send(m, 0x03, at14: Block);
    }

    static void RunMs(PcMachine m, double ms) => m.Run(m.Scheduler.MsToTicks(ms));

    [Fact]
    public void Driver_ReportsTheTracks()
    {
        var (cue, data) = MixedDisc();
        using var m = MachineWithCd(cue);
        Ioctl(m, 0x0A);
        Assert.Equal(1, m.Memory.Read8(Block + 1));
        Assert.Equal(3, m.Memory.Read8(Block + 2));
        uint end = (uint)data + 125 + 150;
        Assert.Equal(end / 75 << 8 | end % 75, m.Memory.Read32(Block + 3));
        Ioctl(m, 0x0B, 1);
        Assert.Equal(0x40, m.Memory.Read8(Block + 6));
        Ioctl(m, 0x0B, 3);
        uint start = (uint)data + 85 + 150;
        Assert.Equal(start / 75 << 8 | start % 75, m.Memory.Read32(Block + 2));
        Assert.Equal(0, m.Memory.Read8(Block + 6));
        Assert.NotEqual(0, Ioctl(m, 0x0B, 4) & 0x8000); // no hay pista 4
    }

    [Fact]
    public void Play_SoundsPausesResumesAndEnds()
    {
        var (cue, data) = MixedDisc();
        using var m = MachineWithCd(cue);
        Assert.NotEqual(0, Send(m, 0x84, 0, 0, 10) & 0x8000); // la pista 1 es de datos

        DrainAudio(m);
        Assert.Equal(0x0300, Send(m, 0x84, 0, (uint)data, 75)); // pista 2 entera: ocupado
        RunMs(m, 200);
        Assert.Contains(DrainAudio(m), v => Math.Abs(v - 6000 / 32768f * 0.6f) < 1e-4);

        Ioctl(m, 0x0C); // canal Q: pista 2, en torno a 200 ms (15 marcos)
        Assert.Equal(2, m.Memory.Read8(Block + 2));
        Assert.InRange(m.Memory.Read8(Block + 6), 14, 20);

        Assert.Equal(0x0100, Send(m, 0x85)); // pausa
        DrainAudio(m);
        RunMs(m, 100);
        Assert.All(DrainAudio(m), v => Assert.Equal(0, v));
        Ioctl(m, 0x0F);
        Assert.Equal(1, m.Memory.Read16(Block + 1));

        Assert.Equal(0x0300, Send(m, 0x88)); // sigue
        RunMs(m, 100);
        Assert.Contains(DrainAudio(m), v => v > 0.1f);
        RunMs(m, 800);
        Assert.Equal(0x0100, Ioctl(m, 0x06)); // ha acabado: ya no está ocupado
        Assert.False(m.CdAudio.IsPlaying);

        // Con direccionamiento Red Book y el volumen a cero en el canal izquierdo
        m.Memory.Write8(Block, 3);
        m.Memory.Load(Block + 1, [0, 0, 1, 255, 2, 0, 3, 0]);
        Send(m, 0x0C, at14: Block);
        uint start = (uint)data + 150;
        DrainAudio(m);
        Assert.Equal(0x0300, Send(m, 0x84, 1, start / 75 << 8 | start % 75, 75));
        RunMs(m, 50);
        Assert.Equal(4000 / 32768f * 0.6f / 2, DrainAudio(m).Max(), 4);

        // Al cambiar el disco se calla
        m.Redirector!.ChangeMedia(m.Redirector.CdRomDrives.Single(), null);
        Assert.False(m.CdAudio.IsPlaying);
    }

    [Fact]
    public void Music_ContinuesAfterLoadingASnapshot()
    {
        var (cue, data) = MixedDisc();
        using var m = MachineWithCd(cue);
        Send(m, 0x84, 0, (uint)data, 75);
        RunMs(m, 100);
        using var stream = new MemoryStream();
        MachineSnapshot.Save(m, new SnapshotInfo(), stream);
        stream.Position = 0;
        using var copy = MachineSnapshot.Load(stream, _ => throw new InvalidOperationException()).Machine;
        DrainAudio(copy);
        RunMs(copy, 100);
        Assert.Contains(DrainAudio(copy), v => v > 0.1f);
        Assert.InRange(copy.CdAudio.Position, (uint)data + 14, (uint)data + 20);
    }
}
