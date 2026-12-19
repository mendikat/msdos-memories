namespace Emu.Config;

/// <summary>Joystick (puerto de juegos) y mando del anfitrión.</summary>
public sealed class InputConfig
{
    /// <summary>Hay puerto de juegos en 201h. Se aplica al encender la máquina.</summary>
    public bool GamePort { get; set; } = true;

    /// <summary>Los mandos de Xbox (XInput) del anfitrión mueven el joystick y pulsan las teclas asignadas.</summary>
    public bool UseGamepad { get; set; } = true;

    /// <summary>
    /// Botones del mando que pulsan una tecla en lugar de un botón del joystick: nombre del botón
    /// (<see cref="PadButtons"/>) → nombre de la tecla (los de Emu.Machine.Input.PcKeys). Los que no están aquí
    /// actúan como el joystick: A, B, X, Y son los botones 1-4.
    /// </summary>
    public Dictionary<string, string> PadKeys { get; set; } = DefaultPadKeys();

    /// <summary>Botones del mando que se pueden asignar, con su nombre para mostrar.</summary>
    public static readonly (string Id, string Name)[] PadButtons =
    [
        ("A", "A"), ("B", "B"), ("X", "X"), ("Y", "Y"),
        ("Up", N("Cruceta arriba")), ("Down", N("Cruceta abajo")), ("Left", N("Cruceta izquierda")), ("Right", N("Cruceta derecha")),
        ("Start", N("Start (Menú)")), ("Back", N("Back (Vista)")),
        ("LB", N("Botón superior izquierdo (LB)")), ("RB", N("Botón superior derecho (RB)")),
        ("LT", N("Gatillo izquierdo (LT)")), ("RT", N("Gatillo derecho (RT)")),
        ("LS", N("Pulsar el stick izquierdo")), ("RS", N("Pulsar el stick derecho")),
    ];

    public static Dictionary<string, string> DefaultPadKeys() => new()
    {
        ["Up"] = "Arriba", ["Down"] = "Abajo", ["Left"] = "Izquierda", ["Right"] = "Derecha",
        ["Start"] = "Intro", ["Back"] = "Esc",
    };
}

/// <summary>Qué hay conectado a un puerto serie.</summary>
public enum SerialMode
{
    /// <summary>El puerto no existe.</summary>
    None,
    /// <summary>Existe, sin nada conectado.</summary>
    Empty,
    /// <summary>Ratón serie de Microsoft.</summary>
    Mouse,
    /// <summary>Módem Hayes por TCP.</summary>
    Modem,
    /// <summary>Cable null-modem por TCP.</summary>
    NullModem,
}

public sealed class SerialPortConfig
{
    public SerialMode Mode { get; set; } = SerialMode.Empty;

    /// <summary>Módem: puerto TCP donde se esperan llamadas (null: solo marcar). Null-modem: puerto donde se escucha.</summary>
    public int? ListenPort { get; set; }

    /// <summary>Null-modem sin <see cref="ListenPort"/>: equipo y puerto al que conectarse.</summary>
    public string? Host { get; set; }
    public int Port { get; set; } = 23;

    public override string ToString() => Mode switch
    {
        SerialMode.None => T("no instalado"),
        SerialMode.Empty => T("sin nada conectado"),
        SerialMode.Mouse => T("ratón serie"),
        SerialMode.Modem => ListenPort is { } p ? T($"módem (escucha en el puerto {p})") : T("módem"),
        SerialMode.NullModem => ListenPort is { } p ? T($"null-modem (escucha en el puerto {p})") : $"null-modem → {Host}:{Port}",
        _ => Mode.ToString(),
    };
}

/// <summary>Qué hay conectado al puerto paralelo.</summary>
public enum ParallelMode
{
    None,
    Printer,
    Covox,
    DisneySoundSource,
}

/// <summary>Formato de lo impreso.</summary>
public enum PrintOutput
{
    Pdf,
    Text,
    Raw,
}

public sealed class PortsConfig
{
    public SerialPortConfig Com1 { get; set; } = new() { Mode = SerialMode.Empty };
    public SerialPortConfig Com2 { get; set; } = new() { Mode = SerialMode.Modem };
    public ParallelMode Lpt1 { get; set; } = ParallelMode.Printer;
    public PrintOutput PrintOutput { get; set; } = PrintOutput.Pdf;

    /// <summary>Carpeta de lo impreso; null: Documentos\MS-DOS Memories\Impresiones.</summary>
    public string? PrintFolder { get; set; }

    public string ResolvePrintFolder() => PrintFolder ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Emu.Core.AppInfo.Name, "Impresiones");
}

/// <summary>Red IPX de la máquina.</summary>
public enum NetworkMode
{
    Off,
    /// <summary>La partida se abre en este equipo (con el servidor).</summary>
    Host,
    /// <summary>Se une a la de <see cref="NetworkConfig.Host"/>.</summary>
    Join,
}

/// <summary>Partidas en red: IPX sobre UDP, compatible con IPXNET de DOSBox.</summary>
public sealed class NetworkConfig
{
    public NetworkMode Mode { get; set; } = NetworkMode.Off;

    /// <summary>Equipo que ha abierto la partida (nombre o IP).</summary>
    public string? Host { get; set; }

    /// <summary>Puerto UDP del servidor (213 es el de DOSBox).</summary>
    public int Port { get; set; } = 213;

    public override string ToString() => Mode switch
    {
        NetworkMode.Host => T($"partida en este equipo, puerto {Port}"),
        NetworkMode.Join => T($"unido a {Host}:{Port}"),
        _ => T("sin red"),
    };
}

/// <summary>Cómo se escala la imagen de la pantalla emulada.</summary>
public enum ScreenFilter
{
    /// <summary>Píxeles nítidos (vecino más próximo).</summary>
    Sharp,
    /// <summary>Nítido sin desigualdades: se amplía a un múltiplo entero y el último paso se suaviza.</summary>
    SharpSmooth,
    /// <summary>Suavizado (bilineal).</summary>
    Smooth,
    /// <summary>Monitor CRT: líneas de barrido, suavizado y viñeta.</summary>
    Crt,
}

/// <summary>Carpetas de capturas de pantalla, sonido y vídeo (null: las de imágenes, música y vídeos del usuario).</summary>
public sealed class CaptureConfig
{
    public string? Folder { get; set; }

    public string ResolveFolder(Environment.SpecialFolder kind) =>
        Folder ?? Path.Combine(Environment.GetFolderPath(kind), Emu.Core.AppInfo.Name);
}
