using System.Text.Json.Serialization;
using Emu.Core;
using Emu.Core.X86;
using Emu.Storage;

namespace Emu.Config;

/// <summary>Configuración completa del emulador (se guarda como config.json).</summary>
public sealed class EmulatorConfig
{
    /// <summary>Clave del perfil activo dentro de <see cref="Profiles"/>.</summary>
    public string ActiveProfile { get; set; } = "6.22";

    /// <summary>Un perfil por versión de MS-DOS.</summary>
    public Dictionary<string, DosProfile> Profiles { get; set; } = new();

    /// <summary>Idioma de los menús, los diálogos y los avisos.</summary>
    public UiLanguage Language { get; set; } = UiLanguage.Spanish;

    public MachineConfig Machine { get; set; } = new();

    public DisplayConfig Display { get; set; } = new();

    public SoundConfig Sound { get; set; } = new();

    public InputConfig Input { get; set; } = new();

    public PortsConfig Ports { get; set; } = new();

    public NetworkConfig Network { get; set; } = new();

    public CaptureConfig Capture { get; set; } = new();

    public DiskWriteMode WriteMode { get; set; } = DiskWriteMode.Overlay;

    /// <summary>Carpetas del host montadas como unidades de DOS.</summary>
    public List<DriveMount> Mounts { get; set; } = new();

    public CdRomConfig CdRom { get; set; } = new();

    /// <summary>Imágenes de disquete usadas recientemente en A:, la más reciente primero.</summary>
    [JsonConverter(typeof(AppRelativePathListConverter))]
    public List<string> RecentFloppies { get; set; } = new();

    public const int MaxRecentFloppies = 10;

    /// <summary>Pone <paramref name="path"/> al principio de <see cref="RecentFloppies"/>.</summary>
    public void AddRecentFloppy(string path)
    {
        RecentFloppies.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentFloppies.Insert(0, path);
        if (RecentFloppies.Count > MaxRecentFloppies) RecentFloppies.RemoveRange(MaxRecentFloppies, RecentFloppies.Count - MaxRecentFloppies);
    }

    [JsonIgnore]
    public DosProfile? Active => Profiles.GetValueOrDefault(ActiveProfile);
}

public sealed class DosProfile
{
    public string DisplayName { get; set; } = "";

    /// <summary>Imagen de disco duro de arranque (C:).</summary>
    public string? HardDisk { get; set; }

    /// <summary>
    /// Imágenes de disquete disponibles para la unidad A: (p. ej. discos de instalación). Las relativas lo son a la
    /// carpeta de la aplicación.
    /// </summary>
    [JsonConverter(typeof(AppRelativePathListConverter))]
    public List<string> Floppies { get; set; } = new();

    /// <summary>Arrancar desde A: en lugar de C:.</summary>
    public bool BootFromFloppy { get; set; }
}

public sealed class MachineConfig
{
    public CpuModel Cpu { get; set; } = CpuModel.I80486;
    public int MemoryMB { get; set; } = 32;

    /// <summary>Instrucciones por milisegundo (equivalente a "cycles" de DOSBox).</summary>
    public int CyclesPerMs { get; set; } = 30_000;

    /// <summary>
    /// Usar 4DOS como intérprete de órdenes (completado con Tab, historial, alias). Se instala en C:\4DOS y se
    /// pone SHELL= en CONFIG.SYS, en el overlay.
    /// </summary>
    public bool Use4Dos { get; set; } = true;

    /// <summary>Formato antiguo (ahora <see cref="SoundConfig.SoundBlaster"/>): se lee para migrarlo y no se vuelve a escribir.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SoundBlaster { get; set; }

    /// <summary>Volumen del sonido, 0-100.</summary>
    public int Volume { get; set; } = 80;

    public bool Muted { get; set; }
}

public sealed class DisplayConfig
{
    /// <summary>Tarjeta de vídeo que declara la BIOS. Se aplica al encender la máquina.</summary>
    public VideoAdapter Adapter { get; set; } = VideoAdapter.Svga;

    /// <summary>
    /// Resolución del monitor en pantalla completa, como "800x600". Null: la del escritorio (no se cambia el modo).
    /// </summary>
    public string? FullScreenResolution { get; set; }

    /// <summary>En pantalla completa la imagen se estira hasta los bordes; false: conserva la proporción 4:3.</summary>
    public bool FullScreenStretch { get; set; } = true;

    /// <summary>Escalado de la imagen: nítido, suavizado o CRT.</summary>
    public ScreenFilter Filter { get; set; } = ScreenFilter.Sharp;

    /// <summary>
    /// Color de fondo de la pantalla de texto ("#RRGGBB") en lugar del negro (color 0 de DOS). Null: el original.
    /// </summary>
    public string? TextBackground { get; set; }

    /// <summary>Color del texto ("#RRGGBB") en lugar del gris claro (color 7 de DOS). Null: el original.</summary>
    public string? TextForeground { get; set; }

    /// <summary>Interpreta "#RRGGBB" como 0xFFRRGGBB; null si está vacío o no es válido.</summary>
    public static uint? ParseColor(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var hex = text.Trim().TrimStart('#');
        return hex.Length == 6 && uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out uint rgb)
            ? 0xFF000000 | rgb : null;
    }

    /// <summary>Interpreta <see cref="FullScreenResolution"/>; null si es la del escritorio o no es válida.</summary>
    public static (int Width, int Height)? ParseResolution(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var parts = text.ToLowerInvariant().Replace('×', 'x').Split('x', StringSplitOptions.TrimEntries);
        return parts.Length == 2 && int.TryParse(parts[0], out int w) && int.TryParse(parts[1], out int h) && w >= 320 && h >= 200
            ? (w, h) : null;
    }
}

/// <summary>Tarjetas de sonido. Los cambios se aplican al encender la máquina (salvo la salida MIDI).</summary>
public sealed class SoundConfig
{
    /// <summary>Hay Sound Blaster. Se añade SET BLASTER a AUTOEXEC.BAT en el overlay.</summary>
    public bool SoundBlaster { get; set; } = true;

    /// <summary>Modelo: 2.0, Pro 2 o 16 (como el "sbtype" de DOSBox, que también usa la 16 por omisión).</summary>
    public SoundBlasterModel BlasterModel { get; set; } = SoundBlasterModel.Sb16;

    /// <summary>Puerto base de la Sound Blaster (220h, 240h, 260h o 280h).</summary>
    [JsonConverter(typeof(HexPortConverter))]
    public int BlasterPort { get; set; } = 0x220;

    public int BlasterIrq { get; set; } = 7;

    public int BlasterDma { get; set; } = 1;

    /// <summary>DMA de 16 bits de la Sound Blaster 16 (5, 6 o 7).</summary>
    public int BlasterHighDma { get; set; } = 5;

    /// <summary>
    /// Chip FM en 388h (AdLib) y en la Sound Blaster: OPL2 con la 2.0 o sin Sound Blaster, OPL3 con la Pro 2 y la 16.
    /// </summary>
    public bool Adlib { get; set; } = true;

    /// <summary>Interfaz MIDI MPU-401 en 330h, en modo UART.</summary>
    public bool Mpu401 { get; set; } = true;

    /// <summary>Nombre del dispositivo MIDI de Windows; null: el asignador MIDI (normalmente Microsoft GS Wavetable Synth).</summary>
    public string? MidiDevice { get; set; }

    /// <summary>Banco de instrumentos SoundFont (.sf2) del sintetizador propio.</summary>
    public string? SoundFont { get; set; }

    /// <summary>La música MIDI suena con <see cref="SoundFont"/> en el mezclador, y no por <see cref="MidiDevice"/>.</summary>
    public bool UseSoundFont { get; set; }

    /// <summary>Hay Gravis Ultrasound. Se añade SET ULTRASND a AUTOEXEC.BAT en el overlay.</summary>
    public bool Gus { get; set; }

    /// <summary>Puerto base de la Gravis Ultrasound (210h-260h).</summary>
    [JsonConverter(typeof(HexPortConverter))]
    public int GusPort { get; set; } = 0x240;

    public int GusIrq { get; set; } = 5;

    public int GusDma { get; set; } = 3;

    public static readonly int[] GusPorts = [0x210, 0x220, 0x230, 0x240, 0x250, 0x260];
    public static readonly int[] GusIrqs = [2, 3, 5, 7, 11, 12, 15];
    public static readonly int[] GusDmas = [1, 3, 5, 6, 7];

    public static readonly int[] BlasterPorts = [0x220, 0x240, 0x260, 0x280];
    public static readonly int[] BlasterIrqs = [2, 3, 5, 7, 10];
    public static readonly int[] BlasterDmas = [0, 1, 3];
    public static readonly int[] BlasterHighDmas = [5, 6, 7];
}

/// <summary>Puertos de E/S en hexadecimal ("220"), como los escriben DOSBox y la variable BLASTER.</summary>
sealed class HexPortConverter : JsonConverter<int>
{
    public override int Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options) =>
        reader.TokenType == System.Text.Json.JsonTokenType.Number
            ? reader.GetInt32()
            : Convert.ToInt32(reader.GetString()!.Trim().TrimEnd('h', 'H'), 16);

    public override void Write(System.Text.Json.Utf8JsonWriter writer, int value, System.Text.Json.JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString("X"));
}

/// <summary>Unidad de CD-ROM (imágenes ISO) con MSCDEX emulado.</summary>
public sealed class CdRomConfig
{
    public bool Enabled { get; set; } = true;

    /// <summary>Letra fija, o null para la primera libre desde D: (tras las carpetas montadas).</summary>
    public char? Letter { get; set; }

    /// <summary>Imagen insertada (se vuelve a insertar al arrancar), o null si está vacía.</summary>
    public string? Image { get; set; }

    /// <summary>Letra que usará el CD: la fija o la primera libre desde D: que no use una carpeta montada.</summary>
    public char ResolveLetter(IEnumerable<char> usedLetters)
    {
        if (Letter is { } fixedLetter) return char.ToUpperInvariant(fixedLetter);
        var used = usedLetters.Select(char.ToUpperInvariant).ToHashSet();
        for (char c = 'D'; c <= 'Z'; c++)
            if (!used.Contains(c)) return c;
        return 'Z';
    }
}

public sealed class DriveMount
{
    /// <summary>Letra de unidad (D..Z).</summary>
    public char Letter { get; set; }

    /// <summary>Carpeta del anfitrión, o archivo comprimido (.zip, .7z, .rar) que se extrae a la caché y se monta.</summary>
    public string Path { get; set; } = "";

    public bool ReadOnly { get; set; }

    /// <summary>Es un archivo comprimido, no una carpeta.</summary>
    [JsonIgnore]
    public bool IsArchive => System.IO.File.Exists(Path) && Emu.Storage.ArchiveDrive.IsArchive(Path);

    public override string ToString() => $"{Letter}: → {Path}{(ReadOnly ? T(" (solo lectura)") : "")}";
}
