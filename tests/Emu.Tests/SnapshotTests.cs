using Emu.Core.X86;
using Emu.Machine;
using Emu.Machine.Input;
using Emu.Machine.Snapshots;
using Emu.Machine.Video;
using Emu.Storage;
using static Emu.Tests.TestPrograms;

namespace Emu.Tests;

/// <summary>Instantáneas: guardar la máquina, seguir, cargarla y comprobar que continúa exactamente igual.</summary>
public class SnapshotTests
{
    static MemoryStream Save(PcMachine m, SnapshotInfo? info = null)
    {
        var stream = new MemoryStream();
        MachineSnapshot.Save(m, info ?? new SnapshotInfo(), stream);
        stream.Position = 0;
        return stream;
    }

    [Fact]
    public void RestoredMachine_ContinuesExactlyLikeTheOriginal()
    {
        using var m = new PcMachine(new MachineOptions
        {
            Cpu = CpuModel.I80386, CyclesPerMs = 5_000, Gus = true, Video = Emu.Core.VideoAdapter.S3Trio64,
        });
        m.Run(m.Scheduler.MsToTicks(300));
        // Cuenta interrupciones del temporizador y lee el contador del PIT: depende de los eventos programados
        Load(m,
            0xF4,                         // hlt
            0xFF, 0x06, 0x00, 0x08,       // inc word [0800h]
            0xE4, 0x40,                   // in al,40h
            0xA2, 0x02, 0x08,             // mov [0802h],al
            0xEB, 0xF5);                  // jmp al principio
        m.Run(m.Scheduler.MsToTicks(300));
        m.Bios.PasteText("pendiente");    // teclas a medio teclear también se guardan

        using var snapshot = Save(m);
        m.Run(m.Scheduler.MsToTicks(700));

        var loaded = MachineSnapshot.Load(snapshot, _ => throw new InvalidOperationException("no hay discos"));
        using var copy = loaded.Machine;
        copy.Run(copy.Scheduler.MsToTicks(700));

        Assert.True(m.Memory.Read16(0x800) > 10);
        Assert.Equal(m.Scheduler.Now, copy.Scheduler.Now);
        Assert.Equal(m.Cpu.EIP, copy.Cpu.EIP);
        Assert.Equal(m.Memory.Read16(0x800), copy.Memory.Read16(0x800));
        Assert.True(m.Memory.Ram.AsSpan(0, 0x100000).SequenceEqual(copy.Memory.Ram.AsSpan(0, 0x100000)), "La memoria difiere");
        Assert.NotNull(copy.Gus);
        Assert.NotNull(copy.S3);
        Assert.Same(copy.S3, copy.Vga.S3);
    }

    [SkippableImageFact("hd622.img")]
    public void DiskChanges_GoBackToHowTheyWereWhenSaving()
    {
        string path = TestImages.Path("hd622.img");
        var hd = DiskImage.Open(path, DiskWriteMode.Discard);
        using var m = new PcMachine(new MachineOptions
        {
            Cpu = CpuModel.I80386, CyclesPerMs = 5_000, HardDisk = hd, Fonts = FontSet.Load([hd], cacheDir: null),
        });
        Assert.True(RunUntil(m, @"C:\>", 40), Screen(m));
        // Sin caracteres que cambien con KEYB SP (el ">" de la distribución de EE. UU. sería ":")
        TypeLines(m, "copy autoexec.bat X.TXT", "cls");
        // SMARTDRV escribe con retraso: hay que esperar a que llegue al disco para que haya algo que restaurar
        m.Run(m.Scheduler.MsToTicks(8000));
        int modified = ((OverlayBlockDevice)hd).ModifiedSectors;
        Assert.True(modified > 0);

        using var snapshot = Save(m, new SnapshotInfo { HardDisk = new SnapshotDisk(path, DiskWriteMode.Discard) });
        TypeLines(m, "del X.TXT", "type X.TXT");
        Assert.Contains("File not found", Screen(m));
        m.Run(m.Scheduler.MsToTicks(8000)); // el borrado también llega al disco del original

        var loaded = MachineSnapshot.Load(snapshot, d => DiskImage.Open(d.Path, d.Mode));
        using var copy = loaded.Machine;
        Assert.Same(loaded.HardDisk, copy.HardDisk.Media);
        Assert.Equal(modified, ((OverlayBlockDevice)loaded.HardDisk!).ModifiedSectors);
        TypeLines(copy, "type X.TXT");
        Assert.True(Screen(copy).Contains("SMARTDRV"), Screen(copy));
        Assert.DoesNotContain("File not found", Screen(copy));
    }

    [Fact]
    public void HostFoldersAndCd_AreReopenedWhenLoading()
    {
        string dir = Directory.CreateTempSubdirectory("snap").FullName;
        try
        {
            string folder = Directory.CreateDirectory(Path.Combine(dir, "juegos")).FullName;
            string iso = Path.Combine(dir, "disco.iso");
            IsoBuilder.Write(iso, "DISCO", new Dictionary<string, byte[]> { ["LEEME.TXT"] = "hola"u8.ToArray() });
            var cd = Emu.HostFs.HostDrive.CdRom('G', Emu.HostFs.Iso9660Image.Open(iso));
            using var m = new PcMachine(new MachineOptions
            {
                Cpu = CpuModel.I80386, CyclesPerMs = 5_000,
                // Una lista (una expresión de colección crearía un tipo del ensamblado de pruebas, que no se guarda)
                HostDrives = new List<Emu.HostFs.HostDrive> { new('P', folder, readOnly: true), cd },
            });
            m.Run(m.Scheduler.MsToTicks(300));

            using var snapshot = Save(m);
            var loaded = MachineSnapshot.Load(snapshot, _ => throw new InvalidOperationException());
            using var copy = loaded.Machine;
            Assert.Equal([new SnapshotFolder('P', folder, true)], loaded.Info.Folders);
            Assert.Equal(new SnapshotCd('G', iso), loaded.Info.CdRom);
            var drives = copy.Options.HostDrives;
            Assert.Equal(['P', 'G'], drives.Select(d => d.Letter));
            Assert.Same(loaded.Drives[1], copy.Redirector!.CdRomDrives.Single());
            Assert.Equal("DISCO", drives[1].Image!.VolumeLabel);
            Assert.NotSame(cd.Image, drives[1].Image);
            m.Dispose();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SnapshotOfAnotherBuild_IsRejected()
    {
        using var m = NewMachine();
        var info = new SnapshotInfo();
        var stream = Save(m, info);
        // Se reescribe info.json con otro identificador de compilación
        var other = new MemoryStream();
        using (var source = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Read, leaveOpen: true))
        using (var target = new System.IO.Compression.ZipArchive(other, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in source.Entries)
            {
                using var input = entry.Open();
                using var output = target.CreateEntry(entry.FullName).Open();
                if (entry.FullName == "info.json")
                {
                    string json = new StreamReader(input).ReadToEnd().Replace(info.BuildId, "otra");
                    output.Write(System.Text.Encoding.UTF8.GetBytes(json));
                }
                else input.CopyTo(output);
            }
        }
        other.Position = 0;
        var ex = Assert.Throws<InvalidOperationException>(() => MachineSnapshot.Load(other, _ => throw new InvalidOperationException()));
        Assert.Contains("otra versión", ex.Message);
    }

    static string Screen(PcMachine m) => string.Join("\n", ScreenRenderer.GetTextLines(m));

    static bool RunUntil(PcMachine m, string text, double maxSeconds)
    {
        for (int s = 0; s < maxSeconds; s++)
        {
            m.Run(m.Scheduler.MsToTicks(1000));
            if (Screen(m).Contains(text, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    static void TypeLines(PcMachine m, params string[] lines)
    {
        foreach (string line in lines)
        {
            m.Keyboard.EnqueueFromHost(UsKeyboard.ForText(line + "\n"));
            m.Run(m.Scheduler.MsToTicks(2000));
        }
    }
}
