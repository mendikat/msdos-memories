using Emu.Storage;
using Emu.Storage.Fat;

namespace Emu.Machine.Dos;

/// <summary>
/// Utilidades de DOS propias del emulador, que se copian al disco C: (sobre el overlay, como 4DOS).
/// Por ahora CDPLAY.COM, un reproductor de CD de audio por MSCDEX (su fuente es tools/dos/cdplay.js).
/// </summary>
public static class DosTools
{
    public const string CdPlayName = "CDPLAY.COM";

    /// <summary>Los bytes de CDPLAY.COM, incrustados en el ensamblado.</summary>
    public static byte[] CdPlay
    {
        get
        {
            using var stream = typeof(DosTools).Assembly.GetManifestResourceStream("Emu.Machine.Dos.CDPLAY.COM")
                ?? throw new InvalidOperationException(T("Falta el recurso CDPLAY.COM."));
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
    }

    /// <summary>
    /// Copia CDPLAY.COM a C:\DOS (o a la raíz si no hay C:\DOS), donde lo encuentra el PATH habitual.
    /// Si ya está igual no hace nada; si es distinto (una versión anterior) lo sustituye.
    /// Devuelve la ruta en DOS donde se ha copiado, o null si no había nada que hacer.
    /// Lanza <see cref="IOException"/> si el disco no tiene un volumen FAT legible o no cabe.
    /// </summary>
    public static string? InstallCdPlay(IBlockDevice disk)
    {
        var volume = FatVolume.Open(disk) ?? throw new IOException(T("El disco de arranque no tiene un volumen FAT legible."));
        bool hasDos = volume.ListDirectory(@"\")!.Any(e => e.IsDirectory && e.Name.Equals("DOS", StringComparison.OrdinalIgnoreCase));
        string path = hasDos ? @"\DOS\" + CdPlayName : @"\" + CdPlayName;

        byte[] program = CdPlay;
        var existing = volume.ReadFile(path);
        if (existing is not null && existing.AsSpan().SequenceEqual(program)) return null;
        bool ok = existing is not null ? volume.OverwriteFile(path, program) : volume.WriteFile(path, program);
        if (!ok) throw new IOException(T($"No se pudo copiar {CdPlayName} a C:{path[..path.LastIndexOf('\\')]}\\."));
        return "C:" + path;
    }
}
