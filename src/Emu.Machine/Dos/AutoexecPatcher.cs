using System.Text;
using Emu.Storage;
using Emu.Storage.Fat;

namespace Emu.Machine.Dos;

/// <summary>
/// Ajustes de AUTOEXEC.BAT que hace el emulador sobre el overlay (la imagen original no cambia): SET BLASTER y la
/// retirada de la línea de DOSKEY que añadían versiones anteriores.
/// </summary>
public static class AutoexecPatcher
{
    /// <summary>Línea con la que versiones anteriores del emulador cargaban DOSKEY (ya no se usa: 4DOS tiene historial).</summary>
    public const string DoskeyLine = @"LH C:\DOS\DOSKEY >NUL";

    /// <summary>
    /// Quita de AUTOEXEC.BAT la línea <see cref="DoskeyLine"/> si la añadió una versión anterior del emulador (un
    /// DOSKEY puesto por el usuario no se toca). Devuelve una descripción del cambio, o null si no había nada que hacer.
    /// </summary>
    public static string? RemoveDoskey(IBlockDevice disk)
    {
        var volume = FatVolume.Open(disk);
        if (volume?.ReadFile(@"\AUTOEXEC.BAT") is not { } data) return null;

        var lines = Encoding.Latin1.GetString(data).TrimEnd('\x1A').Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        int ours = lines.FindIndex(l => l.Trim().Equals(DoskeyLine, StringComparison.OrdinalIgnoreCase));
        if (ours < 0) return null;
        lines.RemoveAt(ours);
        return Write(volume, lines) ? "DOSKEY quitado de AUTOEXEC.BAT" : null;
    }

    /// <summary>Línea que leen los programas para encontrar la Sound Blaster (dirección, IRQ, DMA y tipo).</summary>
    public static string BlasterLine(int port, int irq, int dma, Emu.Core.SoundBlasterModel model = Emu.Core.SoundBlasterModel.Sb2,
        int highDma = Emu.Hardware.Audio.SoundBlaster.DefaultHighDma, bool mpu401 = false) =>
        "SET BLASTER=" + Emu.Hardware.Audio.SoundBlaster.BlasterVariable(port, irq, dma, model, highDma, mpu401);

    /// <summary>Las líneas con el formato exacto que escribe el emulador (con cualquier configuración) son suyas.</summary>
    static readonly System.Text.RegularExpressions.Regex OurBlaster =
        new(@"^SET BLASTER=A2[2468]0 I\d{1,2} D\d( H\d)?( P330)? T[346]$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// Pone en AUTOEXEC.BAT la línea SET BLASTER de la tarjeta configurada, o la quita si <paramref name="line"/> es null.
    /// Una línea anterior del emulador con otros valores se sustituye; un SET BLASTER distinto puesto por el usuario no se toca.
    /// </summary>
    public static string? SetBlaster(IBlockDevice disk, string? line) => SetVariable(disk, "BLASTER", OurBlaster, line);

    /// <summary>
    /// Línea que leen los programas para encontrar la Gravis Ultrasound: puerto, DMA de reproducción y de grabación,
    /// IRQ del GF1 y del MIDI (la tarjeta emulada usa el mismo DMA y la misma IRQ para ambos).
    /// </summary>
    public static string UltrasndLine(int port, int irq, int dma) => $"SET ULTRASND={port:X3},{dma},{dma},{irq},{irq}";

    static readonly System.Text.RegularExpressions.Regex OurUltrasnd =
        new(@"^SET ULTRASND=2[1-6]0,(\d),\1,(\d{1,2}),\2$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Como <see cref="SetBlaster"/>, con SET ULTRASND.</summary>
    public static string? SetUltrasnd(IBlockDevice disk, string? line) => SetVariable(disk, "ULTRASND", OurUltrasnd, line);

    static string? SetVariable(IBlockDevice disk, string name, System.Text.RegularExpressions.Regex ourLine, string? line)
    {
        var volume = FatVolume.Open(disk);
        if (volume?.ReadFile(@"\AUTOEXEC.BAT") is not { } data) return null;
        var lines = Encoding.Latin1.GetString(data).TrimEnd('\x1A').Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);

        int ours = lines.FindIndex(l => ourLine.IsMatch(l.Trim()));
        if (line is null)
        {
            if (ours < 0) return null;
            lines.RemoveAt(ours);
            return Write(volume, lines) ? $"SET {name} quitado de AUTOEXEC.BAT" : null;
        }
        if (ours >= 0)
        {
            if (lines[ours].Trim().Equals(line, StringComparison.OrdinalIgnoreCase)) return null;
            lines[ours] = line;
            return Write(volume, lines) ? $"AUTOEXEC.BAT: {line}" : null;
        }
        if (lines.Any(l => l.TrimStart().StartsWith($"SET {name}", StringComparison.OrdinalIgnoreCase))) return null;

        // Al principio, tras @ECHO OFF: así está definida aunque AUTOEXEC.BAT termine lanzando un menú o programa
        int echo = lines.FindIndex(l => l.TrimStart().StartsWith("@ECHO OFF", StringComparison.OrdinalIgnoreCase));
        lines.Insert(echo + 1, line);
        return Write(volume, lines) ? $"SET {name} añadido a AUTOEXEC.BAT" : null;
    }

    static bool Write(FatVolume volume, List<string> lines) =>
        volume.OverwriteFile(@"\AUTOEXEC.BAT", Encoding.Latin1.GetBytes(string.Join("\r\n", lines) + "\r\n"));
}
