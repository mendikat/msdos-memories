using System.Text;
using Emu.Storage;
using Emu.Storage.Fat;

namespace Emu.Machine.Dos;

/// <summary>
/// Instala 4DOS 8.00 (intérprete de órdenes libre de JP Software: completado con Tab, historial, alias...)
/// en C:\4DOS y lo pone como intérprete principal con SHELL= en CONFIG.SYS. Todo sobre el overlay, así que la
/// imagen original no cambia. Si el usuario tenía su propia línea SHELL= se comenta y se restaura al desactivarlo.
/// </summary>
public static class FourDosInstaller
{
    public const string TargetDirectory = @"\4DOS";

    /// <summary>Ficheros que se copian (los que falten en el origen se omiten, salvo 4DOS.COM).</summary>
    public static readonly string[] Files = ["4DOS.COM", "4HELP.EXE", "4DOS.HLP", "LICENSE.TXT", "README.TXT", "INTRO.TXT"];

    /// <summary>/P: intérprete permanente que ejecuta AUTOEXEC.BAT. /E: entorno de 1 KB.</summary>
    public const string ShellLine = @"SHELL=C:\4DOS\4DOS.COM C:\4DOS /E:1024 /P";

    const string DisabledPrefix = "REM [4DOS] ";

    /// <summary>
    /// Activa o desactiva 4DOS. Devuelve una descripción del cambio, o null si no había nada que hacer.
    /// Lanza <see cref="InvalidOperationException"/> si falta 4DOS.COM o no cabe en el disco.
    /// </summary>
    public static string? Apply(IBlockDevice disk, string? sourceDirectory, bool enabled)
    {
        var volume = FatVolume.Open(disk) ?? throw new InvalidOperationException(T("El disco de arranque no tiene un volumen FAT legible."));
        var lines = ReadLines(volume);

        if (!enabled)
        {
            if (lines is null || !lines.Any(IsOurLine)) return null;
            lines.RemoveAll(IsOurLine);
            for (int i = 0; i < lines.Count; i++)
                if (lines[i].StartsWith(DisabledPrefix, StringComparison.OrdinalIgnoreCase)) lines[i] = lines[i][DisabledPrefix.Length..];
            WriteLines(volume, lines);
            return "4DOS desactivado (CONFIG.SYS vuelve a su intérprete)";
        }

        string? source = sourceDirectory is null ? null : Path.Combine(sourceDirectory, "4DOS.COM");
        if (source is null || !File.Exists(source))
            throw new InvalidOperationException(T("No se encuentra 4DOS.COM junto al emulador; se arranca con COMMAND.COM."));

        bool copied = CopyFiles(volume, sourceDirectory!);
        lines ??= [];
        if (lines.Any(IsOurLine)) return copied ? "4DOS actualizado en C:\\4DOS" : null;

        for (int i = 0; i < lines.Count; i++)
            if (lines[i].TrimStart().StartsWith("SHELL", StringComparison.OrdinalIgnoreCase) && lines[i].TrimStart()[5..].TrimStart().StartsWith('='))
                lines[i] = DisabledPrefix + lines[i];
        lines.Add(ShellLine);
        WriteLines(volume, lines);
        return "4DOS instalado en C:\\4DOS y puesto como intérprete (SHELL= en CONFIG.SYS)";
    }

    static bool IsOurLine(string line) => line.Trim().Equals(ShellLine, StringComparison.OrdinalIgnoreCase);

    static bool CopyFiles(FatVolume volume, string sourceDirectory)
    {
        var present = Files.Select(f => Path.Combine(sourceDirectory, f)).Where(File.Exists).ToList();
        var existing = volume.ListDirectory(TargetDirectory);
        var pending = present.Where(p =>
        {
            var entry = existing?.FirstOrDefault(e => e.Name.Equals(Path.GetFileName(p), StringComparison.OrdinalIgnoreCase));
            return entry is null || entry.Size != new FileInfo(p).Length;
        }).ToList();
        if (pending.Count == 0) return false;

        long needed = pending.Sum(p => new FileInfo(p).Length) + 64 * 1024;
        if (volume.FreeBytes < needed)
            throw new InvalidOperationException(T($"No cabe 4DOS en C: (hacen falta {needed / 1024} KB libres); se arranca con COMMAND.COM."));
        if (!volume.CreateDirectory(TargetDirectory))
            throw new InvalidOperationException(T("No se pudo crear C:\\4DOS; se arranca con COMMAND.COM."));
        foreach (string p in pending)
        {
            if (!volume.WriteFile($@"{TargetDirectory}\{Path.GetFileName(p)}", File.ReadAllBytes(p)))
                throw new InvalidOperationException(T($"No se pudo copiar {Path.GetFileName(p)} a C:\\4DOS."));
        }
        return true;
    }

    static List<string>? ReadLines(FatVolume volume)
    {
        if (volume.ReadFile(@"\CONFIG.SYS") is not { } data) return null;
        var lines = Encoding.Latin1.GetString(data).TrimEnd('\x1A').Replace("\r\n", "\n").Split('\n').ToList();
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    static void WriteLines(FatVolume volume, List<string> lines)
    {
        byte[] bytes = Encoding.Latin1.GetBytes(string.Join("\r\n", lines) + "\r\n");
        bool ok = volume.ListDirectory(@"\")!.Any(e => e.Name.Equals("CONFIG.SYS", StringComparison.OrdinalIgnoreCase))
            ? volume.OverwriteFile(@"\CONFIG.SYS", bytes)
            : volume.WriteFile(@"\CONFIG.SYS", bytes);
        if (!ok) throw new InvalidOperationException(T("No se pudo actualizar CONFIG.SYS para 4DOS."));
    }
}
