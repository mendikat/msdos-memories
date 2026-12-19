using System.Security.Cryptography;
using System.Text;
using SharpCompress.Archives;

namespace Emu.Storage;

/// <summary>
/// Un archivo comprimido (.zip, .7z, .rar) montado como unidad de DOS: se extrae una vez a una carpeta de la caché y
/// se monta esa carpeta. Lo que el programa escribe (partidas guardadas, configuración) se queda en la carpeta y se
/// conserva entre sesiones; el archivo original no se modifica.
/// </summary>
public static class ArchiveDrive
{
    public static bool IsArchive(string path) => FloppySetImporter.IsArchive(path) && !Directory.Exists(path);

    /// <summary>Carpeta de la caché para <paramref name="archivePath"/> (exista o no todavía).</summary>
    public static string FolderFor(string archivePath, string cacheRoot)
    {
        string full = Path.GetFullPath(archivePath);
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full.ToUpperInvariant())))[..8];
        string name = new string(Path.GetFileNameWithoutExtension(full).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
        return Path.Combine(cacheRoot, $"{name}-{hash}");
    }

    /// <summary>
    /// Devuelve la carpeta extraída. Extrae si no existe o si el archivo ha cambiado desde la última vez (entonces se
    /// sobrescriben los ficheros del archivo; los creados por el programa se conservan).
    /// </summary>
    public static string Prepare(string archivePath, string cacheRoot)
    {
        var info = new FileInfo(archivePath);
        if (!info.Exists) throw new FileNotFoundException(T($"No existe {archivePath}"), archivePath);
        string folder = FolderFor(archivePath, cacheRoot);
        string stampPath = folder + ".origen";
        string stamp = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        if (Directory.Exists(folder) && File.Exists(stampPath) && File.ReadAllText(stampPath) == stamp) return folder;

        Directory.CreateDirectory(folder);
        Extract(archivePath, folder);
        File.WriteAllText(stampPath, stamp);
        return folder;
    }

    /// <summary>Borra la carpeta extraída (y con ella lo que el programa hubiera guardado).</summary>
    public static void Delete(string archivePath, string cacheRoot)
    {
        string folder = FolderFor(archivePath, cacheRoot);
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        File.Delete(folder + ".origen");
    }

    static void Extract(string archivePath, string folder)
    {
        string root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using var archive = ArchiveFactory.OpenArchive(archivePath);
        foreach (var entry in archive.Entries)
        {
            if (entry.Key is not { Length: > 0 } key) continue;
            string target = Path.GetFullPath(Path.Combine(root, key.Replace('/', Path.DirectorySeparatorChar)));
            // Rutas con ".." o absolutas que se saldrían de la carpeta: se ignoran
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
            if (entry.IsDirectory)
            {
                Directory.CreateDirectory(target);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (File.Exists(target)) File.SetAttributes(target, FileAttributes.Normal); // al volver a extraer
            using (var input = entry.OpenEntryStream())
            using (var output = File.Create(target))
                input.CopyTo(output);
            if (entry.LastModifiedTime is { } time) File.SetLastWriteTime(target, time);
        }
    }
}
