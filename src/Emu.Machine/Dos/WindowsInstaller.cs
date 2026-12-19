using System.Text;
using Emu.Storage;
using Emu.Storage.Fat;

namespace Emu.Machine.Dos;

/// <summary>
/// Copia una instalación de Windows 3.x (la carpeta WINDOWS de otro PC o de DOSBox) a C:\WINDOWS y deja DOS listo
/// para arrancarla: HIMEM.SYS en CONFIG.SYS, C:\WINDOWS en el PATH y una carpeta para TEMP. Las instalaciones hechas
/// en C:\WINDOWS guardan esa ruta en SYSTEM.INI y PROGMAN.INI, así que no funcionan desde otra unidad sin tocarlos.
/// Se escribe sobre el overlay: la imagen original no cambia.
/// </summary>
public static class WindowsInstaller
{
    public const string TargetDirectory = @"\WINDOWS";

    /// <summary>Resultado: ficheros copiados, omitidos (nombre que no es 8.3) y cambios en los ficheros de arranque.</summary>
    public sealed record Result(int Copied, IReadOnlyList<string> Skipped, IReadOnlyList<string> Changes);

    /// <summary>¿Parece la carpeta de una instalación de Windows 3.x?</summary>
    public static bool LooksLikeWindows(string directory) =>
        File.Exists(Path.Combine(directory, "WIN.COM")) && File.Exists(Path.Combine(directory, "SYSTEM.INI"));

    /// <summary>¿Puede arrancar en modo 386 mejorado (el único que tiene Windows for Workgroups 3.11)?</summary>
    public static bool HasEnhancedMode(string directory) =>
        File.Exists(Path.Combine(directory, "WIN386.EXE")) || File.Exists(Path.Combine(directory, "SYSTEM", "WIN386.EXE"));

    /// <summary>
    /// Copia <paramref name="sourceDirectory"/> a C:\WINDOWS (solo lo que falta o ha cambiado de tamaño) y ajusta
    /// CONFIG.SYS y AUTOEXEC.BAT. Lanza <see cref="InvalidOperationException"/> si no cabe o no se puede escribir.
    /// </summary>
    public static Result Install(IBlockDevice disk, string sourceDirectory)
    {
        var volume = FatVolume.Open(disk) ?? throw new InvalidOperationException(T("El disco C: no tiene un volumen FAT legible."));

        var skipped = new List<string>();
        var pending = new List<(string Source, string Target)>();
        Plan(volume, sourceDirectory, TargetDirectory, pending, skipped);

        long needed = pending.Sum(p => new FileInfo(p.Source).Length) + 512 * 1024;
        if (volume.FreeBytes < needed)
            throw new InvalidOperationException(
                T($"No cabe Windows en C:: hacen falta {needed / (1024 * 1024.0):F1} MB libres y hay {volume.FreeBytes / (1024 * 1024.0):F1} MB."));

        foreach (var (source, target) in pending)
        {
            string parent = target[..target.LastIndexOf('\\')];
            if (!volume.CreateDirectory(parent)) throw new InvalidOperationException(T($"No se pudo crear C:{parent}."));
            if (!volume.WriteFile(target, File.ReadAllBytes(source))) throw new InvalidOperationException(T($"No se pudo copiar C:{target}."));
        }
        volume.CreateDirectory(TargetDirectory);
        volume.CreateDirectory(TargetDirectory + @"\TEMP");

        var changes = new List<string>();
        if (EnsureHimem(volume, sourceDirectory) is { } himem) changes.Add(himem);
        changes.AddRange(EnsureAutoexec(volume));
        return new Result(pending.Count, skipped, changes);
    }

    public const string SetupDirectory = @"\WININST";

    /// <summary>Nombre del programa de instalación según el idioma (INSTALAR en español, INSTALL en francés...).</summary>
    static readonly string[] SetupPrograms = ["SETUP.EXE", "INSTALAR.EXE", "INSTALL.EXE"];

    /// <summary>Resultado de preparar la instalación: ficheros copiados, orden a ejecutar y cambio en CONFIG.SYS.</summary>
    public sealed record SetupStage(int Files, string Command, string? ConfigChange);

    /// <summary>
    /// Prepara la instalación: copia los ficheros de todos los discos (ver
    /// <see cref="InstallSourceReader"/>) a C:\WININST, de donde el instalador los lee sin pedir cambios de disco, y
    /// añade HIMEM.SYS a CONFIG.SYS si falta. Lanza <see cref="InvalidOperationException"/> si no hay programa de
    /// instalación o no cabe.
    /// </summary>
    public static SetupStage StageSetup(IBlockDevice disk, IReadOnlyDictionary<string, byte[]> files, Action<string, double>? progress = null)
    {
        var volume = FatVolume.Open(disk) ?? throw new InvalidOperationException(T("El disco C: no tiene un volumen FAT legible."));
        string setup = SetupPrograms.FirstOrDefault(files.ContainsKey)
            ?? throw new InvalidOperationException(T("No está el programa de instalación (SETUP.EXE o INSTALAR.EXE): no parecen los discos de Windows."));
        // Los nombres que no son 8.3 (un LÉEME de la descarga, p. ej.) no son del instalador: se omiten
        files = files.Where(f => IsShortName(f.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);

        var existing = volume.ListDirectory(SetupDirectory);
        var pending = files.Where(f => existing?.FirstOrDefault(e => e.Name.Equals(f.Key, StringComparison.OrdinalIgnoreCase)) is not { } e
                                       || e.Size != f.Value.Length).ToList();
        long needed = pending.Sum(f => (long)f.Value.Length) + 20L * 1024 * 1024; // y lo que ocupará Windows instalado
        if (volume.FreeBytes < needed)
            throw new InvalidOperationException(
                T($"No cabe en C:: hacen falta unos {needed / (1024 * 1024.0):F0} MB libres (los disquetes y Windows instalado) y hay {volume.FreeBytes / (1024 * 1024.0):F1} MB."));

        if (!volume.CreateDirectory(SetupDirectory)) throw new InvalidOperationException(T($"No se pudo crear C:{SetupDirectory}."));
        long total = Math.Max(1, pending.Sum(f => (long)f.Value.Length)), done = 0;
        foreach (var (name, data) in pending)
        {
            progress?.Invoke(name, (double)done / total);
            if (!volume.WriteFile($@"{SetupDirectory}\{name}", data)) throw new InvalidOperationException(T($"No se pudo copiar {name} a C:{SetupDirectory}."));
            done += data.Length;
        }

        string? himem = EnsureHimem(volume, sourceDirectory: null);
        return new SetupStage(pending.Count, $@"C:{SetupDirectory}\{Path.GetFileNameWithoutExtension(setup)}", himem);
    }

    static void Plan(FatVolume volume, string source, string target, List<(string, string)> pending, List<string> skipped)
    {
        var existing = volume.ListDirectory(target);
        foreach (string file in Directory.GetFiles(source).Order(StringComparer.OrdinalIgnoreCase))
        {
            string name = Path.GetFileName(file).ToUpperInvariant();
            if (!IsShortName(name)) { skipped.Add(Path.GetRelativePath(source, file)); continue; }
            var entry = existing?.FirstOrDefault(e => !e.IsDirectory && e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (entry is null || entry.Size != new FileInfo(file).Length) pending.Add((file, $@"{target}\{name}"));
        }
        foreach (string dir in Directory.GetDirectories(source).Order(StringComparer.OrdinalIgnoreCase))
        {
            string name = Path.GetFileName(dir).ToUpperInvariant();
            if (!IsShortName(name)) { skipped.Add(Path.GetFileName(dir) + @"\"); continue; }
            Plan(volume, dir, $@"{target}\{name}", pending, skipped);
        }
    }

    static bool IsShortName(string name)
    {
        int dot = name.IndexOf('.');
        string stem = dot < 0 ? name : name[..dot], ext = dot < 0 ? "" : name[(dot + 1)..];
        return stem.Length is > 0 and <= 8 && ext.Length <= 3 && !ext.Contains('.') &&
               (stem + ext).All(c => c < 128 && (char.IsLetterOrDigit(c) || "$%'-_@~`!(){}^#&".Contains(c)));
    }

    /// <summary>Windows no arranca sin un gestor XMS: añade HIMEM.SYS al principio de CONFIG.SYS si no está.</summary>
    static string? EnsureHimem(FatVolume volume, string? sourceDirectory)
    {
        var lines = ReadLines(volume, @"\CONFIG.SYS") ?? [];
        if (lines.Any(l => l.Contains("HIMEM.SYS", StringComparison.OrdinalIgnoreCase) && !IsComment(l))) return null;
        string path = sourceDirectory != null && File.Exists(Path.Combine(sourceDirectory, "HIMEM.SYS")) ? @"C:\WINDOWS\HIMEM.SYS" : @"C:\DOS\HIMEM.SYS";
        lines.Insert(0, $"DEVICE={path}");
        WriteLines(volume, @"\CONFIG.SYS", lines);
        return $"CONFIG.SYS: DEVICE={path}";
    }

    /// <summary>C:\WINDOWS en el PATH y TEMP definida (Windows la usa para los ficheros temporales).</summary>
    static IEnumerable<string> EnsureAutoexec(FatVolume volume)
    {
        var lines = ReadLines(volume, @"\AUTOEXEC.BAT") ?? [];
        var changes = new List<string>();

        int path = lines.FindLastIndex(l => IsPathLine(l.TrimStart()));
        if (path < 0)
        {
            lines.Add(@"PATH C:\DOS;C:\WINDOWS");
            changes.Add(@"AUTOEXEC.BAT: PATH C:\DOS;C:\WINDOWS");
        }
        else if (!lines[path].Split([';', '=', ' '], StringSplitOptions.RemoveEmptyEntries)
                     .Any(p => p.TrimEnd('\\').Equals(@"C:\WINDOWS", StringComparison.OrdinalIgnoreCase)))
        {
            lines[path] = lines[path].TrimEnd().TrimEnd(';') + @";C:\WINDOWS";
            changes.Add($"AUTOEXEC.BAT: {lines[path].Trim()}");
        }

        if (!lines.Any(l => l.TrimStart().StartsWith("SET TEMP", StringComparison.OrdinalIgnoreCase)))
        {
            lines.Insert(path < 0 ? lines.Count : path + 1, @"SET TEMP=C:\WINDOWS\TEMP");
            changes.Add(@"AUTOEXEC.BAT: SET TEMP=C:\WINDOWS\TEMP");
        }

        if (changes.Count > 0) WriteLines(volume, @"\AUTOEXEC.BAT", lines);
        return changes;
    }

    static bool IsPathLine(string line) =>
        line.StartsWith("PATH ", StringComparison.OrdinalIgnoreCase) || line.StartsWith("PATH=", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("SET PATH=", StringComparison.OrdinalIgnoreCase);

    static bool IsComment(string line) => line.TrimStart().StartsWith("REM", StringComparison.OrdinalIgnoreCase) || line.TrimStart().StartsWith(';');

    static List<string>? ReadLines(FatVolume volume, string path)
    {
        if (volume.ReadFile(path) is not { } data) return null;
        var lines = Encoding.Latin1.GetString(data).TrimEnd('\x1A').Replace("\r\n", "\n").Split('\n').ToList();
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    static void WriteLines(FatVolume volume, string path, List<string> lines)
    {
        byte[] bytes = Encoding.Latin1.GetBytes(string.Join("\r\n", lines) + "\r\n");
        bool exists = volume.ListDirectory(@"\")!.Any(e => e.Name.Equals(path.TrimStart('\\'), StringComparison.OrdinalIgnoreCase));
        if (!(exists ? volume.OverwriteFile(path, bytes) : volume.WriteFile(path, bytes)))
            throw new InvalidOperationException(T($"No se pudo actualizar {path.TrimStart('\\')}."));
    }
}
