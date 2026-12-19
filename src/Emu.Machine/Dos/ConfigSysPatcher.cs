using System.Text;
using System.Text.RegularExpressions;
using Emu.Storage;
using Emu.Storage.Fat;

namespace Emu.Machine.Dos;

/// <summary>Ajustes de CONFIG.SYS que necesita el emulador (sobre el overlay: la imagen original no se toca).</summary>
public static partial class ConfigSysPatcher
{
    [GeneratedRegex(@"^\s*LASTDRIVE\s*=\s*([A-Za-z])", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex LastDriveLine();

    /// <summary>
    /// Garantiza LASTDRIVE ≥ <paramref name="needed"/> en el CONFIG.SYS del disco de arranque.
    /// Devuelve una descripción del cambio, null si no hacía falta, o lanza si no se puede.
    /// </summary>
    public static string? EnsureLastDrive(IBlockDevice disk, char needed)
    {
        needed = char.ToUpperInvariant(needed);
        var volume = FatVolume.Open(disk) ?? throw new InvalidOperationException(T("El disco de arranque no tiene un volumen FAT legible."));
        var data = volume.ReadFile(@"\CONFIG.SYS")
                   ?? throw new InvalidOperationException(T("No hay CONFIG.SYS en el disco de arranque; añade LASTDRIVE=Z a mano."));
        string text = Encoding.Latin1.GetString(data).TrimEnd('\x1A');

        var match = LastDriveLine().Match(text);
        if (match.Success && char.ToUpperInvariant(match.Groups[1].Value[0]) >= needed) return null;

        string patched = match.Success
            ? LastDriveLine().Replace(text, "LASTDRIVE=Z", 1)
            : text.TrimEnd('\r', '\n') + "\r\nLASTDRIVE=Z\r\n";
        if (!volume.OverwriteFile(@"\CONFIG.SYS", Encoding.Latin1.GetBytes(patched)))
            throw new InvalidOperationException(T("No se pudo actualizar CONFIG.SYS; añade LASTDRIVE=Z a mano."));
        return match.Success ? $"LASTDRIVE={match.Groups[1].Value.ToUpperInvariant()} → Z" : "LASTDRIVE=Z añadido";
    }
}
