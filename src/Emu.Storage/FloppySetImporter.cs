using System.Text.RegularExpressions;
using SharpCompress.Archives;

namespace Emu.Storage;

/// <summary>Juego de disquetes importado: nombre para el perfil y las imágenes, en orden de instalación.</summary>
public sealed record FloppySet(string DisplayName, string? Version, string? Language, string Directory, IReadOnlyList<string> Images);

/// <summary>
/// Importa los disquetes de instalación de MS-DOS tal como se descargan (p. ej. de WinWorld, que los da en .7z):
/// un archivo comprimido (.7z, .zip, .rar...), una carpeta o imágenes sueltas. Se queda con los ficheros que miden
/// lo que un disquete, los copia a una carpeta propia y los ordena por su número (Disk1, Disk2... Disk10).
/// </summary>
public static partial class FloppySetImporter
{
    /// <summary>Tamaños de disquete: 160K-360K (5,25"), 720K, 1,2M, 1,44M, DMF 1,68M/1,72M y 2,88M.</summary>
    public static readonly long[] FloppySizes = [163840, 184320, 327680, 368640, 737280, 1228800, 1474560, 1720320, 1763328, 2949120];

    static readonly string[] ArchiveExtensions = [".7z", ".zip", ".rar", ".tar", ".gz", ".tgz"];

    public static bool IsArchive(string path) => ArchiveExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    static bool IsFloppySize(long size) => Array.IndexOf(FloppySizes, size) >= 0;

    /// <summary>
    /// Importa los disquetes de <paramref name="sources"/> (un archivo comprimido, una carpeta o varias imágenes) a una
    /// subcarpeta nueva de <paramref name="destinationRoot"/>. Lanza <see cref="InvalidDataException"/> si no hay
    /// ninguna imagen de disquete.
    /// </summary>
    public static FloppySet Import(IReadOnlyList<string> sources, string destinationRoot)
    {
        if (sources.Count == 0) throw new ArgumentException(T("No se ha indicado ningún fichero."), nameof(sources));
        string first = sources[0].TrimEnd('\\', '/');
        string label = System.IO.Directory.Exists(first) ? Path.GetFileName(first) : Path.GetFileNameWithoutExtension(first);
        if (sources.Count > 1) label = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(sources[0]))) ?? label;
        var (version, language, extra) = ParseName(label);
        string displayName = version is null ? label : $"MS-DOS {version}{(extra is null ? "" : $" {extra}")}{(language is null ? "" : $" ({language})")}";

        string directory = UniqueDirectory(destinationRoot, SafeName(version is null ? label : displayName));
        System.IO.Directory.CreateDirectory(directory);
        try
        {
            var images = new List<string>();
            foreach (string source in sources)
            {
                if (System.IO.Directory.Exists(source)) CopyFromFolder(source, directory, images);
                else if (IsArchive(source)) ExtractArchive(source, directory, images);
                else if (IsFloppySize(new FileInfo(source).Length)) images.Add(CopyTo(directory, Path.GetFileName(source), File.OpenRead(source)));
            }
            if (images.Count == 0)
                throw new InvalidDataException(T("No hay ninguna imagen de disquete (de 160 KB a 2,88 MB) en lo que se ha elegido."));
            images.Sort(NaturalCompare);
            return new FloppySet(displayName, version, language, directory, images);
        }
        catch
        {
            try { System.IO.Directory.Delete(directory, recursive: true); } catch (IOException) { }
            throw;
        }
    }

    static void CopyFromFolder(string folder, string directory, List<string> images)
    {
        foreach (string file in System.IO.Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            if (IsArchive(file)) ExtractArchive(file, directory, images);
            else if (IsFloppySize(new FileInfo(file).Length)) images.Add(CopyTo(directory, Path.GetFileName(file), File.OpenRead(file)));
        }
    }

    static void ExtractArchive(string path, string directory, List<string> images)
    {
        using var archive = ArchiveFactory.OpenArchive(path);
        foreach (var entry in archive.Entries)
        {
            if (entry.IsDirectory || entry.Key is null) continue;
            string name = Path.GetFileName(entry.Key.Replace('\\', '/'));
            if (IsFloppySize(entry.Size))
            {
                images.Add(CopyTo(directory, name, entry.OpenEntryStream()));
            }
            else if (IsArchive(name) && entry.Size < 64 * 1024 * 1024)
            {
                // Archivo dentro del archivo (algunos juegos traen un .zip por disco)
                string temp = Path.Combine(Path.GetTempPath(), $"msdos-{Guid.NewGuid():N}{Path.GetExtension(name)}");
                try
                {
                    using (var input = entry.OpenEntryStream())
                    using (var output = File.Create(temp)) input.CopyTo(output);
                    ExtractArchive(temp, directory, images);
                }
                finally { File.Delete(temp); }
            }
        }
    }

    static string CopyTo(string directory, string name, Stream input)
    {
        using (input)
        {
            string target = Path.Combine(directory, SafeName(name));
            for (int n = 2; File.Exists(target); n++)
                target = Path.Combine(directory, $"{SafeName(Path.GetFileNameWithoutExtension(name))}-{n}{Path.GetExtension(name)}");
            using var output = File.Create(target);
            input.CopyTo(output);
            return target;
        }
    }

    /// <summary>
    /// Versión, idioma y edición a partir del nombre de la descarga, p. ej.
    /// "Microsoft MS-DOS 6.22 [Spanish] (3.5)" → ("6.22", "español", null);
    /// "Microsoft DOS 6.22 (Upgrade) (3.5)" → ("6.22", null, "Upgrade").
    /// </summary>
    public static (string? Version, string? Language, string? Extra) ParseName(string name)
    {
        var version = VersionPattern().Match(name);
        var language = LanguagePattern().Match(name);
        string? lang = language.Success ? TranslateLanguage(language.Groups[1].Value.Trim()) : null;
        string? extra = null;
        foreach (Match m in ParenPattern().Matches(name))
        {
            string text = m.Groups[1].Value.Trim();
            if (text is "Upgrade" or "OEM" or "Retail" || text.StartsWith("Plus", StringComparison.OrdinalIgnoreCase)) extra = text;
        }
        if (name.Contains("Supplemental", StringComparison.OrdinalIgnoreCase)) extra = "Supplemental";
        return (version.Success ? version.Groups[1].Value : null, lang, extra);
    }

    static string TranslateLanguage(string english) => english.ToLowerInvariant() switch
    {
        "spanish" => T("español"),
        "english" => T("inglés"),
        "french" => T("francés"),
        "german" => T("alemán"),
        "italian" => T("italiano"),
        "dutch" => T("neerlandés"),
        "portuguese" => T("portugués"),
        "brazilian-portuguese" => T("portugués de Brasil"),
        "swedish" => T("sueco"),
        "russian" => T("ruso"),
        "thai" => T("tailandés"),
        "japanese" => T("japonés"),
        "korean" => T("coreano"),
        "chinese" => T("chino"),
        "danish" => T("danés"),
        "norwegian" => T("noruego"),
        "finnish" => T("finés"),
        "polish" => T("polaco"),
        "czech" => T("checo"),
        "hungarian" => T("húngaro"),
        "turkish" => T("turco"),
        "greek" => T("griego"),
        "hebrew" => T("hebreo"),
        "arabic" => T("árabe"),
        _ => english,
    };

    [GeneratedRegex(@"\bDOS\s+(\d+(?:\.\d+)*[a-z]?)", RegexOptions.IgnoreCase)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"\[([^\]]+)\]")]
    private static partial Regex LanguagePattern();

    [GeneratedRegex(@"\(([^)]+)\)")]
    private static partial Regex ParenPattern();

    static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
    }

    static string UniqueDirectory(string root, string name)
    {
        string path = Path.Combine(root, name);
        for (int n = 2; System.IO.Directory.Exists(path); n++) path = Path.Combine(root, $"{name} ({n})");
        return path;
    }

    /// <summary>Orden natural: "Disk2" antes que "Disk10".</summary>
    public static int NaturalCompare(string? a, string? b)
    {
        a = Path.GetFileName(a) ?? ""; b = Path.GetFileName(b) ?? "";
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
            {
                int si = i, sj = j;
                while (i < a.Length && char.IsDigit(a[i])) i++;
                while (j < b.Length && char.IsDigit(b[j])) j++;
                int cmp = long.Parse(a[si..i]).CompareTo(long.Parse(b[sj..j]));
                if (cmp != 0) return cmp;
            }
            else
            {
                int cmp = char.ToUpperInvariant(a[i]).CompareTo(char.ToUpperInvariant(b[j]));
                if (cmp != 0) return cmp;
                i++; j++;
            }
        }
        return (a.Length - i).CompareTo(b.Length - j);
    }
}
