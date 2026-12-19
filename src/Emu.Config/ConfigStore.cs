using System.Text.Json;
using System.Text.Json.Serialization;

namespace Emu.Config;

/// <summary>Carga, guarda y valida config.json.</summary>
public static class ConfigStore
{
    static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>%APPDATA%\MsDosMemories\config.json, o en la carpeta de EMU_DATA_DIR (para probar sin tocar los datos de uno).</summary>
    public static string DefaultPath => Path.Combine(
        Environment.GetEnvironmentVariable("EMU_DATA_DIR") is { Length: > 0 } folder ? folder
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MsDosMemories"), "config.json");

    /// <summary>
    /// Carga la configuración del usuario. Si no existe, la crea a partir de la plantilla
    /// <paramref name="defaultsPath"/> (o vacía si tampoco existe) y la guarda.
    /// </summary>
    public static EmulatorConfig LoadOrCreate(string path, string? defaultsPath = null)
    {
        if (File.Exists(path)) return Load(path);

        var config = defaultsPath != null && File.Exists(defaultsPath) ? Load(defaultsPath) : new EmulatorConfig();
#if STORE
        config.Language = LanguageFor(System.Globalization.CultureInfo.CurrentUICulture);
#endif
        Save(config, path);
        return config;
    }

    /// <summary>
    /// Idioma del primer arranque en la edición de Microsoft Store, según el de Windows: español si es el español u otra
    /// lengua de España; si no, inglés. Fuera de la Store se empieza siempre en español.
    /// </summary>
    public static Emu.Core.UiLanguage LanguageFor(System.Globalization.CultureInfo windows) =>
        windows.TwoLetterISOLanguageName is "es" or "ca" or "eu" or "gl" ? Emu.Core.UiLanguage.Spanish : Emu.Core.UiLanguage.English;

    public static EmulatorConfig Load(string path) =>
        Migrate(JsonSerializer.Deserialize<EmulatorConfig>(File.ReadAllText(path), Options)
                ?? throw new InvalidDataException(T($"{path} está vacío.")));

    /// <summary>Pasa los ajustes de versiones anteriores a su sitio actual.</summary>
    static EmulatorConfig Migrate(EmulatorConfig config)
    {
        config.Display ??= new DisplayConfig();
        config.Sound ??= new SoundConfig();
        config.Input ??= new InputConfig();
        config.Input.PadKeys ??= InputConfig.DefaultPadKeys();
        config.Ports ??= new PortsConfig();
        config.Ports.Com1 ??= new SerialPortConfig();
        config.Ports.Com2 ??= new SerialPortConfig { Mode = SerialMode.Modem };
        config.Network ??= new NetworkConfig();
        config.Capture ??= new CaptureConfig();
        config.RecentFloppies ??= new List<string>();
        // Disquetes de fuera de la aplicación que ahora se distribuyen con ella (disquetes\<perfil>\): se usa esa copia
        foreach (var (key, profile) in config.Profiles)
            for (int i = 0; i < profile.Floppies.Count; i++)
            {
                if (AppPaths.IsInsideApp(profile.Floppies[i])) continue;
                string shipped = Path.Combine(AppPaths.AppDirectory, "disquetes", key, Path.GetFileName(profile.Floppies[i]));
                if (File.Exists(shipped)) profile.Floppies[i] = Path.GetFullPath(shipped);
            }
        if (config.Machine.SoundBlaster is bool blaster)
        {
            config.Sound.SoundBlaster = blaster;
            config.Machine.SoundBlaster = null;
        }
        return config;
    }

    public static void Save(EmulatorConfig config, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, Serialize(config));
    }

    public static string Serialize(EmulatorConfig config) => JsonSerializer.Serialize(config, Options);

    public static EmulatorConfig Deserialize(string json) =>
        Migrate(JsonSerializer.Deserialize<EmulatorConfig>(json, Options) ?? new EmulatorConfig());

    /// <summary>Devuelve los problemas encontrados (lista vacía si todo es correcto).</summary>
    public static IReadOnlyList<string> Validate(EmulatorConfig config, bool checkFiles = true)
    {
        var problems = new List<string>();

        if (config.Profiles.Count == 0)
        {
            // Primera vez: aún no hay ninguna versión de MS-DOS (la pantalla explica cómo conseguirla)
        }
        else if (config.Active is not { } profile)
        {
            problems.Add(T($"La versión activa '{config.ActiveProfile}' no existe."));
        }
        else if (checkFiles)
        {
            if (profile.HardDisk != null && !File.Exists(profile.HardDisk))
                problems.Add(T($"No existe la imagen de disco duro: {profile.HardDisk}"));
            foreach (var floppy in profile.Floppies.Where(f => !File.Exists(f)))
                problems.Add(T($"No existe la imagen de disquete: {floppy}"));
            if (profile.HardDisk == null && profile.Floppies.Count == 0)
                problems.Add(T($"La versión '{config.ActiveProfile}' no tiene ningún disco."));
        }

        if (config.Machine.MemoryMB is < 1 or > 64)
            problems.Add(T("La memoria debe estar entre 1 y 64 MB."));
        if (config.Machine.CyclesPerMs < 100)
            problems.Add(T("Los ciclos por milisegundo deben ser al menos 100."));
        var sound = config.Sound;
        if (!SoundConfig.BlasterPorts.Contains(sound.BlasterPort))
            problems.Add(T($"Puerto de la Sound Blaster no válido ({sound.BlasterPort:X}h): usa 220, 240, 260 o 280."));
        if (!SoundConfig.BlasterIrqs.Contains(sound.BlasterIrq))
            problems.Add(T($"IRQ de la Sound Blaster no válida ({sound.BlasterIrq}): usa 2, 3, 5, 7 o 10."));
        if (!SoundConfig.BlasterDmas.Contains(sound.BlasterDma))
            problems.Add(T($"DMA de la Sound Blaster no válido ({sound.BlasterDma}): usa 0, 1 o 3."));
        if (!SoundConfig.BlasterHighDmas.Contains(sound.BlasterHighDma))
            problems.Add(T($"DMA de 16 bits de la Sound Blaster no válido ({sound.BlasterHighDma}): usa 5, 6 o 7."));
        if (sound.Gus)
        {
            if (!SoundConfig.GusPorts.Contains(sound.GusPort))
                problems.Add(T($"Puerto de la Gravis Ultrasound no válido ({sound.GusPort:X}h): usa de 210 a 260."));
            if (!SoundConfig.GusIrqs.Contains(sound.GusIrq))
                problems.Add(T($"IRQ de la Gravis Ultrasound no válida ({sound.GusIrq}): usa 2, 3, 5, 7, 11, 12 o 15."));
            if (!SoundConfig.GusDmas.Contains(sound.GusDma))
                problems.Add(T($"DMA de la Gravis Ultrasound no válido ({sound.GusDma}): usa 1, 3, 5, 6 o 7."));
            if (sound.SoundBlaster)
            {
                if (sound.GusPort == sound.BlasterPort)
                    problems.Add(T($"La Gravis Ultrasound y la Sound Blaster no pueden compartir el puerto {sound.GusPort:X}h."));
                if (sound.GusIrq == sound.BlasterIrq)
                    problems.Add(T($"La Gravis Ultrasound y la Sound Blaster no pueden compartir la IRQ {sound.GusIrq}."));
                if (sound.GusDma == sound.BlasterDma || sound.BlasterModel == Emu.Core.SoundBlasterModel.Sb16 && sound.GusDma == sound.BlasterHighDma)
                    problems.Add(T($"La Gravis Ultrasound y la Sound Blaster no pueden compartir el DMA {sound.GusDma}."));
            }
        }
        foreach (var (name, port) in new[] { ("COM1", config.Ports.Com1), ("COM2", config.Ports.Com2) })
        {
            if (port.ListenPort is { } listen && listen is < 1 or > 65535)
                problems.Add(T($"{name}: puerto de escucha no válido ({listen})."));
            if (port.Mode == SerialMode.NullModem && port.ListenPort is null && string.IsNullOrWhiteSpace(port.Host))
                problems.Add(T($"{name}: el null-modem necesita un puerto donde escuchar o un equipo al que conectarse."));
            if (port.Mode == SerialMode.NullModem && port.ListenPort is null && port.Port is < 1 or > 65535)
                problems.Add(T($"{name}: puerto TCP no válido ({port.Port})."));
        }
        if (config.Ports.Com1.Mode == SerialMode.Mouse && config.Ports.Com2.Mode == SerialMode.Mouse)
            problems.Add(T("Solo puede haber un ratón serie: está en COM1 y en COM2."));
        if (config.Network.Mode == NetworkMode.Join && string.IsNullOrWhiteSpace(config.Network.Host))
            problems.Add(T("Red: falta el equipo al que unirse."));
        if (config.Network.Mode != NetworkMode.Off && config.Network.Port is < 1 or > 65535)
            problems.Add(T($"Red: puerto UDP no válido ({config.Network.Port})."));

        if (config.Display.FullScreenResolution is { } res && DisplayConfig.ParseResolution(res) is null)
            problems.Add(T($"Resolución de pantalla completa no válida: '{res}' (por ejemplo, 800x600)."));
        foreach (var (name, color) in new[] { (T("fondo"), config.Display.TextBackground), (T("texto"), config.Display.TextForeground) })
            if (!string.IsNullOrWhiteSpace(color) && DisplayConfig.ParseColor(color) is null)
                problems.Add(T($"Color de {name} no válido: '{color}' (por ejemplo, #33FF33)."));

        var seen = new HashSet<char>();
        foreach (var mount in config.Mounts)
        {
            char letter = char.ToUpperInvariant(mount.Letter);
            if (letter is < 'D' or > 'Z')
                problems.Add(T($"Letra de unidad no válida '{mount.Letter}': usa de D a Z (A-C son de los discos emulados)."));
            else if (!seen.Add(letter))
                problems.Add(T($"La letra {letter}: está montada más de una vez."));
            if (checkFiles && !Directory.Exists(mount.Path) && !mount.IsArchive)
                problems.Add(T($"{letter}: no existe la carpeta o el archivo comprimido: {mount.Path}"));
        }

        if (config.CdRom is { Enabled: true, Letter: { } cdLetter })
        {
            char letter = char.ToUpperInvariant(cdLetter);
            if (letter is < 'D' or > 'Z')
                problems.Add(T($"Letra del CD-ROM no válida '{cdLetter}': usa de D a Z."));
            else if (seen.Contains(letter))
                problems.Add(T($"La letra {letter}: es a la vez una carpeta montada y el CD-ROM."));
        }

        return problems;
    }
}
