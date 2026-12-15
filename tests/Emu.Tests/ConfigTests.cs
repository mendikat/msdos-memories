using Emu.Config;
using Emu.Storage;
using Emu.Core.X86;

namespace Emu.Tests;

public class ConfigTests
{
    static EmulatorConfig Sample() => new()
    {
        ActiveProfile = "6.22",
        Profiles = { ["6.22"] = new DosProfile { DisplayName = "MS-DOS 6.22", HardDisk = "hd622.img" } },
        Mounts =
        {
            new DriveMount { Letter = 'P', Path = @"D:\juegos" },
            new DriveMount { Letter = 'R', Path = @"D:\programas", ReadOnly = true },
        },
    };

    [Fact]
    public void RoundTrip_PreservesValues()
    {
        var json = ConfigStore.Serialize(Sample());
        var back = ConfigStore.Deserialize(json);

        Assert.Contains("\"I80486\"", json); // enums como texto legible
        Assert.Equal("MS-DOS 6.22", back.Active!.DisplayName);
        Assert.Equal(CpuModel.I80486, back.Machine.Cpu);
        Assert.Equal(DiskWriteMode.Overlay, back.WriteMode);
        Assert.Equal(['P', 'R'], back.Mounts.Select(m => m.Letter));
        Assert.True(back.Mounts[1].ReadOnly);
    }

    [Fact]
    public void Sound_MigratesOldSettingAndWritesPortsInHex()
    {
        var old = ConfigStore.Deserialize("""{ "machine": { "soundBlaster": false }, "sound": { "blasterPort": "240" } }""");
        Assert.False(old.Sound.SoundBlaster);
        Assert.Null(old.Machine.SoundBlaster);
        Assert.Equal(0x240, old.Sound.BlasterPort);

        var json = ConfigStore.Serialize(old);
        Assert.DoesNotContain("\"soundBlaster\": false,\n    \"volume\"", json.Replace("\r\n", "\n")); // ya no está en machine
        Assert.Contains("\"blasterPort\": \"240\"", json);
        Assert.Contains("\"adapter\": \"Svga\"", json);
    }

    [Theory]
    [InlineData("800x600", 800, 600)]
    [InlineData("1024 × 768", 1024, 768)]
    public void Display_ParsesFullScreenResolution(string text, int w, int h) =>
        Assert.Equal((w, h), DisplayConfig.ParseResolution(text));

    [Fact]
    public void Validate_RejectsBadSoundBlasterSettings()
    {
        var config = Sample();
        config.Sound.BlasterIrq = 4;
        config.Display.FullScreenResolution = "grande";
        var problems = ConfigStore.Validate(config, checkFiles: false);
        Assert.Contains(problems, p => p.Contains("IRQ"));
        Assert.Contains(problems, p => p.Contains("Resolución"));
    }

    [Fact]
    public void Validate_AcceptsSampleIgnoringFiles()
    {
        Assert.Empty(ConfigStore.Validate(Sample(), checkFiles: false));
    }

    [Theory]
    [InlineData('C')]
    [InlineData('A')]
    [InlineData('1')]
    public void Validate_RejectsReservedOrInvalidLetters(char letter)
    {
        var config = Sample();
        config.Mounts[0].Letter = letter;
        Assert.Contains(ConfigStore.Validate(config, checkFiles: false), p => p.Contains("Letra"));
    }

    [Fact]
    public void Validate_RejectsDuplicateLetters()
    {
        var config = Sample();
        config.Mounts[1].Letter = 'p';
        Assert.Contains(ConfigStore.Validate(config, checkFiles: false), p => p.Contains("más de una vez"));
    }

    [Fact]
    public void CdRom_TakesTheFirstFreeLetter_OrAFixedOneThatDoesNotClash()
    {
        var config = Sample();
        var cd = new CdRomConfig();
        Assert.Equal('F', cd.ResolveLetter(['D', 'e', 'P'])); // D, E y P son carpetas
        Assert.Equal('D', cd.ResolveLetter([]));
        cd.Letter = 'r';
        Assert.Equal('R', cd.ResolveLetter(['D']));

        config.CdRom = new CdRomConfig { Letter = config.Mounts[0].Letter };
        Assert.Contains(ConfigStore.Validate(config, checkFiles: false), p => p.Contains("CD-ROM"));
        config.CdRom = new CdRomConfig { Letter = 'B' };
        Assert.Contains(ConfigStore.Validate(config, checkFiles: false), p => p.Contains("CD-ROM"));
    }

    [Fact]
    public void Gus_DefaultsDoNotClashWithTheSoundBlaster_ButSharedResourcesAreRejected()
    {
        var config = Sample();
        config.Sound.Gus = true;
        Assert.Empty(ConfigStore.Validate(config, checkFiles: false)); // 240h/5/3 frente a 220h/7/1 (y H5)
        config.Sound.GusIrq = 7;
        config.Sound.GusDma = 5;
        config.Sound.GusPort = 0x270;
        var problems = ConfigStore.Validate(config, checkFiles: false);
        Assert.Contains(problems, p => p.Contains("IRQ 7"));
        Assert.Contains(problems, p => p.Contains("DMA 5"));
        Assert.Contains(problems, p => p.Contains("Puerto de la Gravis"));
        Assert.Contains("\"gusPort\": \"270\"", ConfigStore.Serialize(config));
    }

    [Fact]
    public void Validate_RejectsMissingProfile()
    {
        var config = Sample();
        config.ActiveProfile = "3.30";
        Assert.Contains(ConfigStore.Validate(config, checkFiles: false), p => p.Contains("no existe"));
    }

    [Fact]
    public void DefaultTemplate_IsValidJson()
    {
        string path = Path.Combine(FindRepoRoot(), "src", "Emu.App", "config.default.json");
        var config = ConfigStore.Load(path);
        Assert.Empty(config.Profiles); // MS-DOS no viene con el emulador: cada uno importa el suyo
        Assert.Empty(config.Mounts);
        // Un 486DX con coprocesador: los juegos con DOS/4G suelen usar instrucciones del 486 (en un 386 fallan con la excepción 6)
        Assert.Equal(CpuModel.I80486, config.Machine.Cpu);
        Assert.Equal(30_000, config.Machine.CyclesPerMs);
        Assert.Empty(ConfigStore.Validate(config)); // sin versiones no es un error: la pantalla explica qué hacer
    }

    [Fact]
    public void DefaultTemplate_HasNoPathsOfThisComputer()
    {
        // La plantilla va en la release: una ruta como F:/... o C:\Users\... solo existiría en el PC de quien compila
        string text = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "Emu.App", "config.default.json"));
        Assert.DoesNotMatch(@"[A-Za-z]:[/\\]", text);
    }

    [Fact]
    public void Floppies_InsideApp_AreSavedRelative_AndOutsideOnesMigrateToShippedCopy()
    {
        string app = AppPaths.AppDirectory;
        string shipped = Path.Combine(app, "disquetes", "6.22", "disk1.img");
        var config = Sample();
        config.Active!.Floppies = [shipped, @"Z:\fuera\otro.img"];

        string json = ConfigStore.Serialize(config);
        Assert.Contains("\"disquetes/6.22/disk1.img\"", json);
        Assert.Contains("fuera", json);
        Assert.Equal(Path.GetFullPath(shipped), ConfigStore.Deserialize(json).Active!.Floppies[0]);
        Assert.False(AppPaths.IsInsideApp(@"Z:\fuera\otro.img"));

        // Un config antiguo con los disquetes fuera de la aplicación pasa a usar la copia distribuida si existe
        string old = json.Replace("\"disquetes/6.22/disk1.img\"", "\"Z:/viejo/msdos622/disk1.img\"");
        var migrated = ConfigStore.Deserialize(old).Active!.Floppies;
        if (File.Exists(shipped)) Assert.Equal(Path.GetFullPath(shipped), migrated[0]);
        Assert.Equal(@"Z:\fuera\otro.img", migrated[1]);
    }

    internal static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "MsDosMemories.slnx")) || File.Exists(Path.Combine(dir.FullName, "MsDosMemories.sln")))
                return dir.FullName;
        throw new DirectoryNotFoundException("No encuentro la raíz del repositorio.");
    }
}
