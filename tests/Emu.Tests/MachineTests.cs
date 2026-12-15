using Emu.Core.X86;
using Emu.Machine;
using Emu.Machine.Input;
using Emu.Machine.Video;
using Emu.Storage;

namespace Emu.Tests;

/// <summary>Máquina completa: arranque de las imágenes reales y comportamiento del BIOS.</summary>
public class MachineTests
{
    internal static PcMachine Boot(string image, CpuModel cpu = CpuModel.I80186, string? configSys = null,
        string? autoexec = null, IReadOnlyList<Emu.HostFs.HostDrive>? hostDrives = null, bool fourDos = false, bool lastDriveZ = false,
        Emu.Core.VideoAdapter video = Emu.Core.VideoAdapter.Svga, Emu.Machine.Network.IpxOptions? ipx = null)
    {
        var hd = DiskImage.Open(TestImages.Path(image), DiskWriteMode.Discard);
        if (fourDos) Emu.Machine.Dos.FourDosInstaller.Apply(hd, FourDosSource, enabled: true);
        var volume = Emu.Storage.Fat.FatVolume.Open(hd)!;
        if (configSys != null)
            Assert.True(volume.OverwriteFile(@"\CONFIG.SYS", System.Text.Encoding.ASCII.GetBytes(configSys)));
        if (autoexec != null)
            Assert.True(volume.OverwriteFile(@"\AUTOEXEC.BAT", System.Text.Encoding.ASCII.GetBytes(autoexec)));
        if (lastDriveZ) Emu.Machine.Dos.ConfigSysPatcher.EnsureLastDrive(hd, 'Z');
        else if (hostDrives is { Count: > 0 })
            Emu.Machine.Dos.ConfigSysPatcher.EnsureLastDrive(hd, hostDrives.Max(d => d.Letter));
        var fonts = FontSet.Load([hd], cacheDir: null);
        return new PcMachine(new MachineOptions
        {
            Cpu = cpu, CyclesPerMs = 5_000, HardDisk = hd, Fonts = fonts, HostDrives = hostDrives ?? [], Video = video, Ipx = ipx,
        });
    }

    /// <summary>Carpeta con 4DOS que se distribuye con la aplicación (src\Emu.App\4dos).</summary>
    static string FourDosSource
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "MsDosMemories.slnx"))) dir = dir.Parent;
            return Path.Combine(dir!.FullName, "src", "Emu.App", "4dos");
        }
    }

    /// <summary>
    /// SYSINIT de DOS 6.22 reescribe solo el segmento de los vectores 20h-3Fh al reubicarse: el de INT 33h quedaba
    /// en 0019:309B (código de DOS) y cualquier programa que preguntara por el ratón (WIN.COM) se colgaba.
    /// </summary>
    [SkippableImageFact("hd622.img")]
    public void MouseVector_PointsToTheBios_AfterDosBoots()
    {
        using var m = Boot("hd622.img", CpuModel.I80386, configSys: "FILES=30\r\n", autoexec: "@ECHO OFF\r\n");
        Assert.True(RunUntil(m, @"C:\>", 60), Screen(m));
        RunSeconds(m, 0.2);
        Assert.Equal(0xF000, m.Memory.Read16(0x33 * 4 + 2));
        uint handler = 0xF0000u + m.Memory.Read16(0x33 * 4);
        Assert.Equal(0xFE, m.Memory.Read8(handler));      // la trampa del BIOS emulado (FE 38 nn nn)
        Assert.Equal(0x38, m.Memory.Read8(handler + 1));
    }

    [SkippableImageFact("hd622.img")]
    public void FourDos_IsThePrimaryShell_AndCompletesWithTab()
    {
        using var m = Boot("hd622.img", CpuModel.I80386, autoexec: "@ECHO OFF\r\nPATH C:\\DOS\r\n", fourDos: true);
        Assert.True(RunUntil(m, @"c:\>", 60), Screen(m));
        Assert.Contains("4DOS 8.00", Screen(m));

        m.Keyboard.EnqueueFromHost(UsKeyboard.ForText("cd do"));
        RunSeconds(m, 1);
        m.Keyboard.EnqueueFromHost([0x0F, 0x8F]); // Tab
        RunSeconds(m, 1);
        Assert.Contains("cd dos", Screen(m));
        TypeLines(m, "");
        Assert.True(RunUntil(m, @"c:\dos>", 5), Screen(m));
    }

    [SkippableImageFact("hd622.img")]
    public void FourDos_CanBeDisabled_RestoringTheOriginalShell()
    {
        using var hd = DiskImage.Open(TestImages.Path("hd622.img"), DiskWriteMode.Discard);
        var volume = Emu.Storage.Fat.FatVolume.Open(hd)!;
        Assert.True(volume.OverwriteFile(@"\CONFIG.SYS", "FILES=30\r\nSHELL=C:\\COMMAND.COM C:\\ /P\r\n"u8));

        Assert.NotNull(Emu.Machine.Dos.FourDosInstaller.Apply(hd, FourDosSource, enabled: true));
        string Config() => System.Text.Encoding.ASCII.GetString(Emu.Storage.Fat.FatVolume.Open(hd)!.ReadFile(@"\CONFIG.SYS")!);
        Assert.Contains(Emu.Machine.Dos.FourDosInstaller.ShellLine, Config());
        Assert.Contains("REM [4DOS] SHELL=C:\\COMMAND.COM", Config());
        Assert.NotNull(Emu.Storage.Fat.FatVolume.Open(hd)!.ReadFile(@"\4DOS\4DOS.COM"));
        Assert.Null(Emu.Machine.Dos.FourDosInstaller.Apply(hd, FourDosSource, enabled: true)); // ya estaba

        Assert.NotNull(Emu.Machine.Dos.FourDosInstaller.Apply(hd, FourDosSource, enabled: false));
        Assert.Equal("FILES=30\r\nSHELL=C:\\COMMAND.COM C:\\ /P\r\n", Config());
    }

    /// <summary>
    /// CD-ROM: una imagen ISO como unidad R: con MSCDEX emulado. DIR (con la etiqueta del volumen), TYPE, la API de
    /// MSCDEX (instalación, comprobación de unidad, lectura absoluta) y cambio de disco en caliente.
    /// </summary>
    [SkippableImageFact("hd622.img")]
    public void CdRom_IsoIsReadableAsDriveR_WithMscdexApi()
    {
        string dir = Path.Combine(Path.GetTempPath(), "emu-cd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string iso = Path.Combine(dir, "juego.iso");
            IsoBuilder.Write(iso, "MIJUEGO", new Dictionary<string, byte[]>
            {
                ["LEEME.TXT"] = "Hola desde el CD"u8.ToArray(),
                ["DATOS/NIVEL1.DAT"] = Enumerable.Range(0, 5000).Select(i => (byte)i).ToArray(),
            });
            var cd = Emu.HostFs.HostDrive.CdRom('R');
            using var m = Boot("hd622.img", CpuModel.I80386, autoexec: "@ECHO OFF\r\nPROMPT $p$g\r\nPATH C:\\DOS\r\n", hostDrives: [cd]);
            Assert.True(RunUntil(m, @"C:\>", 40), Screen(m));
            RunSeconds(m, 3);

            // Sin disco: la unidad existe pero no está lista
            TypeLines(m, "dir r:");
            Assert.True(RunUntil(m, "Not ready", 10), Screen(m));

            m.Redirector!.ChangeMedia(cd, Emu.HostFs.Iso9660Image.Open(iso));
            TypeLines(m, "cls", "dir r:");
            Assert.True(RunUntil(m, "MIJUEGO", 10), Screen(m));
            Assert.Contains("LEEME    TXT", Screen(m));
            Assert.Contains("DATOS        <DIR>", Screen(m));
            TypeLines(m, @"type r:\leeme.txt", @"copy r:\datos\nivel1.dat c:\nivel1.dat");
            Assert.True(RunUntil(m, "1 file(s) copied", 10), Screen(m));
            Assert.Contains("Hola desde el CD", Screen(m));
            var copied = Emu.Storage.Fat.FatVolume.Open(m.HardDisk.Media!)!.ReadFile(@"\NIVEL1.DAT")!;
            Assert.Equal(Enumerable.Range(0, 5000).Select(i => (byte)i), copied);

            // API de MSCDEX desde código máquina (al final: pisa memoria de DOS)
            TestPrograms.Load(m,
                0xB8, 0x00, 0x15, 0x31, 0xDB, 0xCD, 0x2F, 0x89, 0x1E, 0x00, 0x05, 0x89, 0x0E, 0x02, 0x05, // AX=1500h
                0xB8, 0x0B, 0x15, 0xB9, 0x11, 0x00, 0xCD, 0x2F, 0xA3, 0x04, 0x05, 0x89, 0x1E, 0x06, 0x05, // AX=150Bh, R:
                0xB8, 0x00, 0x90, 0x8E, 0xC0, 0x31, 0xDB,                                               // ES:BX = 9000:0000
                0xB8, 0x08, 0x15, 0xB9, 0x11, 0x00, 0x31, 0xF6, 0xBF, 0x10, 0x00, 0xBA, 0x01, 0x00, 0xCD, 0x2F); // AX=1508h sector 16
            Assert.True(TestPrograms.RunUntilFinished(m));
            Assert.Equal(1, m.Memory.Read16(0x500));      // una unidad de CD
            Assert.Equal('R' - 'A', m.Memory.Read16(0x502)); // la primera es R:
            Assert.NotEqual(0, m.Memory.Read16(0x504));   // R: es un CD
            Assert.Equal(0xADAD, m.Memory.Read16(0x506));
            Assert.Equal("CD001", string.Concat(Enumerable.Range(1, 5).Select(i => (char)m.Memory.Read8(0x90000 + (uint)i))));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [SkippableImageFact("hd622.img")]
    public void CdPlay_IsInstalledInDos_OnlyOnce()
    {
        using var hd = DiskImage.Open(TestImages.Path("hd622.img"), DiskWriteMode.Discard);
        Assert.Equal(@"C:\DOS\CDPLAY.COM", Emu.Machine.Dos.DosTools.InstallCdPlay(hd));
        Assert.Null(Emu.Machine.Dos.DosTools.InstallCdPlay(hd)); // ya está igual
        Assert.Equal(Emu.Machine.Dos.DosTools.CdPlay, Emu.Storage.Fat.FatVolume.Open(hd)!.ReadFile(@"\DOS\CDPLAY.COM"));
    }

    /// <summary>CDPLAY.COM en DOS de verdad: toca desde una pista, para, y avisa de pistas que no hay.</summary>
    [SkippableImageFact("hd622.img")]
    public void CdPlay_PlaysTheAudioTracks()
    {
        string dir = Path.Combine(Path.GetTempPath(), "emu-cdplay-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "CDPLAY.COM"), Emu.Machine.Dos.DosTools.CdPlay);
            string disc = Path.Combine(dir, "disco");
            Directory.CreateDirectory(disc);
            File.WriteAllBytes(Path.Combine(disc, "musica.bin"), new byte[600 * 2352]);
            File.WriteAllText(Path.Combine(disc, "musica.cue"),
                "FILE musica.bin BINARY\nTRACK 01 AUDIO\nINDEX 01 00:00:00\nTRACK 02 AUDIO\nINDEX 01 00:04:00\n");
            var tools = new Emu.HostFs.HostDrive('E', dir, readOnly: true);
            var cd = Emu.HostFs.HostDrive.CdRom('R', Emu.HostFs.Iso9660Image.Open(Path.Combine(disc, "musica.cue")));
            using var m = Boot("hd622.img", CpuModel.I80386, autoexec: "@ECHO OFF\r\nPROMPT $p$g\r\n", hostDrives: [tools, cd]);
            Assert.True(RunUntil(m, @"C:\>", 40), Screen(m));
            RunSeconds(m, 2);

            TypeLines(m, "e:cdplay 2");
            Assert.True(RunUntil(m, "Tocando el CD", 10), Screen(m));
            Assert.True(m.CdAudio.IsPlaying);
            Assert.InRange(m.CdAudio.Position, 300u, 600u); // la pista 2 empieza en 00:04:00 = sector 300

            TypeLines(m, "e:cdplay s");
            Assert.True(RunUntil(m, "CD parado", 10), Screen(m));
            Assert.False(m.CdAudio.IsPlaying);

            TypeLines(m, "e:cdplay 9", "e:cdplay x");
            Assert.True(RunUntil(m, "no est", 10), Screen(m));
            Assert.True(RunUntil(m, "CDPLAY S", 10), Screen(m));

            TypeLines(m, "cls", "e:cdplay");
            Assert.True(RunUntil(m, "Tocando el CD", 10), Screen(m));
            Assert.InRange(m.CdAudio.Position, 0u, 300u);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [SkippableImageFact("hd622.img")]
    public void HostFolder_IsUsableAsDriveP()
    {
        string dir = Path.Combine(Path.GetTempPath(), "emu-p-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "Juegos"));
        try
        {
            // HOLA.COM: mov ah,9 / mov dx,108h / int 21h / ret / "HOLA DESDE P:$"
            File.WriteAllBytes(Path.Combine(dir, "HOLA.COM"), [0xB4, 0x09, 0xBA, 0x08, 0x01, 0xCD, 0x21, 0xC3, .. "HOLA DESDE P:\r\n$"u8]);
            File.WriteAllText(Path.Combine(dir, "Un nombre largo.txt"), "contenido largo");
            File.WriteAllText(Path.Combine(dir, "Juegos", "leeme.txt"), "dentro de juegos");

            // Sin KEYB SP: las teclas simuladas son de la distribución de EE. UU.
            using var m = Boot("hd622.img", CpuModel.I80386, autoexec: "@ECHO OFF\r\nPROMPT $p$g\r\nPATH C:\\DOS\r\n",
                hostDrives: [new Emu.HostFs.HostDrive('P', dir, readOnly: false)]);
            Assert.True(RunUntil(m, @"C:\>", 40), Screen(m));
            RunSeconds(m, 3); // deja que el redirector se instale (sondeo cada segundo)

            TypeLines(m, "p:", "dir");
            Assert.True(RunUntil(m, "UNNOMB~1 TXT", 10), Screen(m));
            Assert.Contains("JUEGOS       <DIR>", Screen(m));

            TypeLines(m, "hola", @"type juegos\leeme.txt");
            Assert.True(RunUntil(m, "dentro de juegos", 10), Screen(m));
            Assert.Contains("HOLA DESDE P:", Screen(m));

            TypeLines(m, "md nuevo", @"echo escrito desde dos> nuevo\nota.txt", @"copy c:\config.sys");
            Assert.True(RunUntil(m, "1 file(s) copied", 10), Screen(m));
            Assert.Equal("escrito desde dos", File.ReadAllText(Path.Combine(dir, "NUEVO", "NOTA.TXT")).Trim());
            Assert.Contains("LASTDRIVE=Z", File.ReadAllText(Path.Combine(dir, "CONFIG.SYS")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// Unidades en caliente: DOS arranca sin ninguna (con LASTDRIVE=Z), se monta P:, se cambia por otra carpeta (como
    /// quien cambia de juego) y se quita, sin reiniciar.
    /// </summary>
    [SkippableImageFact("hd622.img")]
    public void HostDrives_CanBeMountedSwappedAndRemovedWhileDosRuns()
    {
        string root = Path.Combine(Path.GetTempPath(), "emu-hot-" + Guid.NewGuid().ToString("N"));
        string first = Path.Combine(root, "uno"), second = Path.Combine(root, "dos");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        try
        {
            File.WriteAllText(Path.Combine(first, "JUEGO1.EXE"), "1");
            File.WriteAllText(Path.Combine(second, "JUEGO2.EXE"), "2");

            using var m = Boot("hd622.img", CpuModel.I80386, autoexec: "@ECHO OFF\r\nPROMPT $p$g\r\nPATH C:\\DOS\r\n", lastDriveZ: true);
            Assert.True(RunUntil(m, @"C:\>", 40), Screen(m));
            RunSeconds(m, 2);
            TypeLines(m, "dir p:");
            Assert.True(RunUntil(m, "Invalid drive", 10), Screen(m));

            m.Redirector!.AddDrive(new Emu.HostFs.HostDrive('P', first, readOnly: false));
            RunSeconds(m, 2); // el sondeo marca la CDS y engancha INT 2Fh
            TypeLines(m, "cls", "dir p:");
            Assert.True(RunUntil(m, "JUEGO1   EXE", 10), Screen(m));

            m.Redirector.AddDrive(new Emu.HostFs.HostDrive('P', second, readOnly: false));
            RunSeconds(m, 1);
            TypeLines(m, "cls", "dir p:");
            Assert.True(RunUntil(m, "JUEGO2   EXE", 10), Screen(m));
            Assert.DoesNotContain("JUEGO1", Screen(m));

            Assert.True(m.Redirector.RemoveDrive('P'));
            RunSeconds(m, 1);
            TypeLines(m, "cls", "dir p:");
            Assert.True(RunUntil(m, "Invalid drive", 10), Screen(m));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [SkippableImageFact("hd622.img")]
    public void ReadOnlyHostDrive_RejectsWrites()
    {
        string dir = Path.Combine(Path.GetTempPath(), "emu-r-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "datos.txt"), "solo lectura");
            using var m = Boot("hd622.img", CpuModel.I80386, autoexec: "@ECHO OFF\r\nPROMPT $p$g\r\n",
                hostDrives: [new Emu.HostFs.HostDrive('R', dir, readOnly: true)]);
            Assert.True(RunUntil(m, @"C:\>", 40), Screen(m));
            RunSeconds(m, 3);

            TypeLines(m, "type r:datos.txt", "echo x> r:nuevo.txt", "del r:datos.txt");
            Assert.True(RunUntil(m, "solo lectura", 10), Screen(m));
            RunSeconds(m, 3);
            Assert.Equal(["datos.txt"], Directory.GetFiles(dir).Select(Path.GetFileName));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>Ejecuta hasta que la pantalla contiene <paramref name="text"/> o pasa el tiempo máximo emulado.</summary>
    internal static bool RunUntil(PcMachine m, string text, double maxSeconds, int minOccurrences = 1)
    {
        for (int s = 0; s < maxSeconds; s++)
        {
            m.Run(m.Scheduler.MsToTicks(1000));
            var screen = string.Join("\n", ScreenRenderer.GetTextLines(m));
            if (CountOf(screen, text) >= minOccurrences) return true;
        }
        return false;
    }

    static void RunSeconds(PcMachine m, double seconds) => m.Run(m.Scheduler.MsToTicks(seconds * 1000));

    /// <summary>Teclea órdenes de una en una, dejando tiempo a DOS (el búfer del BIOS solo admite 15 teclas).</summary>
    static void TypeLines(PcMachine m, params string[] lines)
    {
        foreach (string line in lines)
        {
            m.Keyboard.EnqueueFromHost(UsKeyboard.ForText(line + "\n"));
            RunSeconds(m, 2);
        }
    }

    static int CountOf(string haystack, string needle)
    {
        int count = 0;
        for (int i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = haystack.IndexOf(needle, i + 1, StringComparison.Ordinal))
            count++;
        return count;
    }

    static string Screen(PcMachine m) => string.Join("\n", ScreenRenderer.GetTextLines(m));

    [SkippableImageTheory]
    [InlineData("hd622.img", "MS-DOS Version 6.22")]
    [InlineData("hd507.img", "MS-DOS Version 5.00")]
    [InlineData("hd401.img", "MS-DOS Version 4.01")]
    public void BootsToPrompt_AndRunsVer(string image, string version)
    {
        using var m = Boot(image);
        Assert.True(RunUntil(m, @"C:\>", 40), "No llegó al prompt:\n" + Screen(m));

        m.Keyboard.EnqueueFromHost(UsKeyboard.ForText("ver\n"));
        Assert.True(RunUntil(m, version, 10, minOccurrences: 2), "VER no respondió:\n" + Screen(m));
    }

    [SkippableImageFact("hd622.img")]
    public void On386_HimemLoadsAndDosGoesHigh()
    {
        using var m = Boot("hd622.img", CpuModel.I80386);
        Assert.True(RunUntil(m, @"C:\>", 40), Screen(m));
        Assert.DoesNotContain("HIMEM.SYS requires", Screen(m));
        m.Keyboard.EnqueueFromHost(UsKeyboard.ForText("mem\n"));
        Assert.True(RunUntil(m, "resident in the high memory area", 10), Screen(m));
        Assert.Contains("15,360K", Screen(m)); // 16 MB - 1 MB de XMS
    }

    [SkippableImageFact("hd622.img")]
    public void On386_Emm386ProvidesUpperMemoryAndEms()
    {
        const string config = "DEVICE=C:\\DOS\\HIMEM.SYS\r\nDEVICE=C:\\DOS\\EMM386.EXE RAM\r\nDOS=HIGH,UMB\r\nFILES=30\r\n";
        using var m = Boot("hd622.img", CpuModel.I80386, config);
        Assert.True(RunUntil(m, @"C:\>", 40), Screen(m));
        // Bajo EMM386 DOS corre en V86 (en un instante dado la CPU puede estar en el anillo 0 de EMM386)
        Assert.True(m.Cpu.ProtectedMode, "EMM386 debería haber activado el modo protegido");
        Assert.True(m.Cpu.PagingEnabled);

        m.Keyboard.EnqueueFromHost(UsKeyboard.ForText("mem\n"));
        Assert.True(RunUntil(m, "Largest free upper memory block", 15), Screen(m));
        Assert.Contains("Expanded (EMS)", Screen(m));
        Assert.DoesNotContain("Upper                  0K", Screen(m));
    }

    /// <summary>
    /// Un cambio de modo pedido desde V86 programa la VGA con OUT reales (además de hacerlo el BIOS por dentro), para
    /// que un monitor que atrape los puertos, como el controlador de vídeo de Windows 386, se entere del modo nuevo.
    /// </summary>
    [SkippableImageFact("hd622.img")]
    public void ModeSetFromV86_ProgramsTheVgaThroughIoPorts()
    {
        const string config = "DEVICE=C:\\DOS\\HIMEM.SYS\r\nDEVICE=C:\\DOS\\EMM386.EXE NOEMS\r\nFILES=30\r\n";
        using var m = Boot("hd622.img", CpuModel.I80386, config);
        Assert.True(RunUntil(m, @"C:\>", 40), Screen(m));

        var crtc = new List<(byte Index, byte Value)>();
        byte index = 0;
        bool attributeEnabled = false;
        m.Io.Trace = (port, value, write) =>
        {
            if (!write) return;
            if (port == 0x3D4) index = value;
            else if (port == 0x3D5) crtc.Add((index, value));
            else if (port == 0x3C0 && value == 0x20) attributeEnabled = true;
        };
        m.Keyboard.EnqueueFromHost(UsKeyboard.ForText("mode co80\n"));
        RunSeconds(m, 3);
        m.Io.Trace = null;

        Assert.True(m.Cpu.ProtectedMode);
        Assert.Contains((byte)0x8F, crtc.Where(w => w.Index == 0x12).Select(w => w.Value)); // 400 líneas: modo 3
        Assert.Contains(crtc, w => w.Index == 0x11 && (w.Value & 0x80) == 0);                // desprotege 0-7 primero
        Assert.True(attributeEnabled, "falta reactivar la paleta (3C0h ← 20h)");
        Assert.Equal(3, m.Memory.Read8(0x449));
    }

    [SkippableImageFact("hd622.img")]
    public void Boots_On8086Too()
    {
        using var m = Boot("hd622.img", CpuModel.I8086);
        Assert.True(RunUntil(m, @"C:\>", 40), Screen(m));
    }

    [SkippableImageFact("hd622.img")]
    public void TimeOfDay_FollowsHostClock()
    {
        using var m = Boot("hd622.img");
        Assert.True(RunUntil(m, @"C:\>", 40));
        m.Keyboard.EnqueueFromHost(UsKeyboard.ForText("time\n"));
        Assert.True(RunUntil(m, "Enter new time", 5), Screen(m));
        // La imagen usa COUNTRY=003: formato de 12 horas ("Current time is  8:40:42.71p")
        int h12 = DateTime.Now.Hour % 12 == 0 ? 12 : DateTime.Now.Hour % 12;
        Assert.Contains($"Current time is {h12}:", Screen(m).Replace("  ", " "));
    }

    [SkippableImageTheory]
    [InlineData(13, 50, 50, 0xFFAA0000u)]  // VGA 320×200×256
    [InlineData(12, 50, 50, 0xFFAA0000u)]  // VGA 640×480×16
    [InlineData(9, 50, 50, 0xFFAA0000u)]   // EGA 640×350×16
    [InlineData(1, 50, 50, 0xFFFF55FFu)]   // CGA 320×200×4: color 2 de la paleta 1 = magenta claro
    public void QBasic_DrawsInGraphicsModes(int screen, int x, int y, uint expected)
    {
        string dir = Path.Combine(Path.GetTempPath(), "emu-g-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            int color = screen == 1 ? 2 : 4;
            File.WriteAllText(Path.Combine(dir, "G.BAS"), $"SCREEN {screen}\r\nLINE (0, 0)-(100, 100), {color}, BF\r\nSLEEP 100\r\n");
            using var m = Boot("hd622.img", CpuModel.I80386, autoexec: "@ECHO OFF\r\nPROMPT $p$g\r\nPATH C:\\DOS\r\n",
                hostDrives: [new Emu.HostFs.HostDrive('P', dir, readOnly: true)]);
            Assert.True(RunUntil(m, @"C:\>", 40), Screen(m));
            RunSeconds(m, 3);

            TypeLines(m, "qbasic /run p:g.bas");
            for (int s = 0; s < 20 && (m.Vga.Graphics[6] & 1) == 0; s++) RunSeconds(m, 1);
            RunSeconds(m, 2);

            var renderer = new ScreenRenderer();
            renderer.Render(m, blinkOn: true, cursorOn: false);
            Assert.True((m.Vga.Graphics[6] & 1) != 0, $"QBasic no pasó a modo gráfico (modo {m.Memory.Read8(0x449):X2}):\n" + Screen(m));
            Assert.Equal(expected, renderer.Pixels[y * renderer.Width + x]);
            Assert.Equal(0xFF000000u, renderer.Pixels[(renderer.Height - 1) * renderer.Width + renderer.Width - 1]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [SkippableImageFact("hd622.img")]
    public void QBasic_SoundStatementPlaysThroughTheSpeaker()
    {
        string dir = Path.Combine(Path.GetTempPath(), "emu-s-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // SOUND no espera a que acabe su nota (como en GW-BASIC): sin la pausa, SYSTEM la cortaría
            File.WriteAllText(Path.Combine(dir, "S.BAS"), "SOUND 440, 36\r\nSLEEP 3\r\nSYSTEM\r\n");
            using var m = Boot("hd622.img", CpuModel.I80386, autoexec: "@ECHO OFF\r\nPROMPT $p$g\r\nPATH C:\\DOS\r\n",
                hostDrives: [new Emu.HostFs.HostDrive('P', dir, readOnly: true)]);
            Assert.True(RunUntil(m, @"C:\>", 40), Screen(m));
            RunSeconds(m, 3);
            TestPrograms.DrainAudio(m);

            m.Keyboard.EnqueueFromHost(UsKeyboard.ForText("qbasic /run p:s.bas\n"));
            double bestRms = 0, frequency = 0;
            for (int s = 0; s < 12; s++)
            {
                RunSeconds(m, 0.5);
                var samples = TestPrograms.DrainAudio(m);
                double sum = 0;
                foreach (float v in samples) sum += v * v;
                double rms = samples.Length == 0 ? 0 : Math.Sqrt(sum / samples.Length);
                if (rms > bestRms)
                {
                    bestRms = rms;
                    int crossings = 0;
                    for (int i = 1; i < samples.Length; i++) if (samples[i - 1] < 0 && samples[i] >= 0) crossings++;
                    frequency = crossings * 44100.0 / samples.Length;
                }
            }
            Assert.True(bestRms > 0.05, $"Sin sonido (RMS {bestRms:F4})");
            Assert.InRange(frequency, 420, 460);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [SkippableImageFact("hd622.img")]
    public void QBasic_MenusRespondToTheMouse()
    {
        using var m = Boot("hd622.img", CpuModel.I80386, autoexec: "@ECHO OFF\r\nPROMPT $p$g\r\nPATH C:\\DOS\r\n");
        Assert.True(RunUntil(m, @"C:\>", 40), Screen(m));
        TypeLines(m, "qbasic");
        Assert.True(RunUntil(m, "Welcome to MS-DOS QBasic", 10), Screen(m));
        Assert.True(m.Mouse.Installed, "QBasic no inicializó el ratón");
        m.Keyboard.EnqueueFromHost(0x01, 0x81); // Esc: cerrar la bienvenida
        RunSeconds(m, 1);

        // Clic en "File" (fila 0, columna 3 → 28,4 en la pantalla virtual de 640×200)
        m.HostMouse.MoveTo(28 / 640.0, 4 / 200.0);
        RunSeconds(m, 0.2);
        m.HostMouse.SetButton(Emu.Machine.Input.HostMouse.Left, true);
        RunSeconds(m, 0.2);
        m.HostMouse.SetButton(Emu.Machine.Input.HostMouse.Left, false);
        Assert.True(RunUntil(m, "Open...", 3), Screen(m));
        Assert.Contains("Save As...", Screen(m));
    }

    [SkippableImageFact("hd622.img")]
    public void SoundBlaster_BlasterVariableIsSetInAutoexec()
    {
        var hd = DiskImage.Open(TestImages.Path("hd622.img"), DiskWriteMode.Discard);
        string standard = Emu.Machine.Dos.AutoexecPatcher.BlasterLine(0x220, 7, 1);
        string other = Emu.Machine.Dos.AutoexecPatcher.BlasterLine(0x240, 5, 3);
        Assert.NotNull(Emu.Machine.Dos.AutoexecPatcher.SetBlaster(hd, standard));
        Assert.Null(Emu.Machine.Dos.AutoexecPatcher.SetBlaster(hd, standard)); // ya estaba
        Assert.NotNull(Emu.Machine.Dos.AutoexecPatcher.SetBlaster(hd, other)); // la sustituye (no añade otra)
        using var m = new PcMachine(new MachineOptions
        {
            Cpu = CpuModel.I80386, CyclesPerMs = 5_000, HardDisk = hd, Fonts = FontSet.Load([hd], cacheDir: null),
            BlasterPort = 0x240, BlasterIrq = 5, BlasterDma = 3,
        });
        Assert.True(RunUntil(m, @"C:\>", 40), Screen(m));
        TypeLines(m, "set");
        Assert.True(RunUntil(m, "BLASTER=A240 I5 D3 T3", 5), Screen(m));
        Assert.DoesNotContain("A220", Screen(m));
    }

    [Fact]
    public void WithoutDisks_ShowsNoBootMessage()
    {
        using var m = new PcMachine(new MachineOptions { CyclesPerMs = 5_000 });
        m.Run(m.Scheduler.MsToTicks(500));
        Assert.Contains("No hay ningún disco de arranque", Screen(m).Replace('·', 'ú'));
    }

    [Fact]
    public void Renderer_DrawsCursorWithForegroundColour()
    {
        using var m = new PcMachine(new MachineOptions { CyclesPerMs = 5_000, Fonts = FontSet.Blank() });
        m.Run(m.Scheduler.MsToTicks(200));
        var renderer = new ScreenRenderer();
        renderer.Render(m, blinkOn: true, cursorOn: true);
        Assert.Equal(720, renderer.Width);
        Assert.Equal(400, renderer.Height);

        int pos = m.Vga.Crtc[0x0E] << 8 | m.Vga.Crtc[0x0F];
        int row = pos / 80, col = pos % 80;
        int cursorLine = m.Vga.Crtc[0x0A] & 0x1F;
        uint pixel = renderer.Pixels[(row * 16 + cursorLine) * 720 + col * 9];
        Assert.Equal(0xFFAAAAAA, pixel); // gris claro: atributo 07

        renderer.Render(m, blinkOn: true, cursorOn: false);
        Assert.Equal(0xFF000000, renderer.Pixels[(row * 16 + cursorLine) * 720 + col * 9]);
    }
}
