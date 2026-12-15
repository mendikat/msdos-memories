using Emu.Storage.Fat;
using SharpCompress.Archives;

namespace Emu.Storage;

/// <summary>
/// Junta los ficheros de un programa de instalación de varios disquetes, venga como venga: imágenes de disquete,
/// un archivo comprimido con imágenes o con los ficheros ya sacados de los discos (así da WinWorld, p. ej., Windows
/// 3.11 en español), una carpeta o ficheros sueltos. Devuelve los ficheros por nombre, sin carpetas: los discos de
/// instalación de la época tienen todo en la raíz y su instalador lo busca así en un solo directorio.
/// </summary>
public static class InstallSourceReader
{
    /// <summary>
    /// Lee todo. Si un nombre se repite en varios discos se queda el último (en orden natural: Disk1, Disk2...).
    /// <paramref name="progress"/> recibe cada fichero leído y la fracción hecha (0 a 1), desde el mismo hilo.
    /// </summary>
    public static Dictionary<string, byte[]> Read(IReadOnlyList<string> sources, Action<string, double>? progress = null)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < sources.Count; i++)
        {
            string source = sources[i];
            // Cada fuente es una parte igual de la barra; dentro, lo que diga su lectura
            void Report(string name, double part) => progress?.Invoke(name, (i + Math.Clamp(part, 0, 1)) / sources.Count);
            if (Directory.Exists(source))
            {
                var list = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Order(Comparer<string>.Create(FloppySetImporter.NaturalCompare)).ToList();
                for (int j = 0; j < list.Count; j++)
                {
                    Report(Path.GetFileName(list[j]), (double)j / list.Count);
                    Add(files, Path.GetFileName(list[j]), File.ReadAllBytes(list[j]));
                }
            }
            else if (FloppySetImporter.IsArchive(source)) ReadArchive(source, files, Report);
            else
            {
                Report(Path.GetFileName(source), 0);
                Add(files, Path.GetFileName(source), File.ReadAllBytes(source));
            }
        }
        return files;
    }

    /// <summary>
    /// Lo descomprime todo de una pasada y después lo ordena. Abrir las entradas una a una es mucho más lento en un
    /// 7z sólido (así es el de Windows 3.11 de WinWorld): cada una se descomprime desde el principio del bloque, y
    /// con sus casi 500 ficheros se iba a minuto y medio en vez de un par de segundos.
    /// </summary>
    static void ReadArchive(string path, Dictionary<string, byte[]> files, Action<string, double> report)
    {
        var entries = new List<(string Key, byte[] Data)>();
        using (var archive = ArchiveFactory.OpenArchive(path))
        {
            long total = Math.Max(1, archive.Entries.Where(e => !e.IsDirectory).Sum(e => e.Size)), done = 0;
            void Take(SharpCompress.Common.IEntry entry, Stream stream)
            {
                report(Path.GetFileName(entry.Key!.Replace('/', '\\')), (double)done / total);
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                entries.Add((entry.Key!, buffer.ToArray()));
                done += entry.Size;
            }

            // La lectura de una pasada solo la admiten los 7z y los sólidos; en un zip cada entrada se abre sin coste
            if (archive.IsSolid || archive.Type == SharpCompress.Common.ArchiveType.SevenZip)
            {
                using var reader = archive.ExtractAllEntries();
                while (reader.MoveToNextEntry())
                {
                    if (reader.Entry.IsDirectory || reader.Entry.Key == null) continue;
                    using var stream = reader.OpenEntryStream();
                    Take(reader.Entry, stream);
                }
            }
            else
            {
                foreach (var entry in archive.Entries.Where(e => !e.IsDirectory && e.Key != null))
                {
                    using var stream = entry.OpenEntryStream();
                    Take(entry, stream);
                }
            }
        }

        foreach (var (key, data) in entries.OrderBy(e => e.Key, Comparer<string>.Create(FloppySetImporter.NaturalCompare)))
        {
            string name = Path.GetFileName(key.Replace('/', '\\'));
            if (FloppySetImporter.IsArchive(name))
            {
                string temp = Path.Combine(Path.GetTempPath(), $"emu-{Guid.NewGuid():N}{Path.GetExtension(name)}");
                try
                {
                    File.WriteAllBytes(temp, data);
                    ReadArchive(temp, files, (n, _) => report(n, 1));
                }
                finally { File.Delete(temp); }
            }
            else Add(files, name, data);
        }
    }

    /// <summary>Una imagen de disquete se abre y se añade su contenido; cualquier otro fichero, tal cual.</summary>
    static void Add(Dictionary<string, byte[]> files, string name, byte[] data)
    {
        if (Array.IndexOf(FloppySetImporter.FloppySizes, (long)data.Length) >= 0 && ReadFloppy(data, files)) return;
        files[name.ToUpperInvariant()] = data;
    }

    static bool ReadFloppy(byte[] image, Dictionary<string, byte[]> files)
    {
        var disk = new MemoryBlockDevice(image);
        if (FatVolume.Open(disk) is not { } fat) return false;
        Collect(fat, @"\", files);
        return true;
    }

    static void Collect(FatVolume fat, string path, Dictionary<string, byte[]> files)
    {
        foreach (var entry in fat.ListDirectory(path) ?? [])
        {
            if (entry.Name is "." or ".." || (entry.Attributes & 0x08) != 0) continue; // etiqueta de volumen y nombres largos
            string full = path == @"\" ? $@"\{entry.Name}" : $@"{path}\{entry.Name}";
            if (entry.IsDirectory) Collect(fat, full, files);
            else if (fat.ReadFile(full) is { } data) files[entry.Name.ToUpperInvariant()] = data;
        }
    }
}

/// <summary>Imagen de disco en memoria, de solo lectura.</summary>
sealed class MemoryBlockDevice(byte[] image) : IBlockDevice
{
    public string Name => "memoria";
    public long SectorCount => image.Length / IBlockDevice.SectorSize;
    public bool IsReadOnly => true;

    public void Read(long lba, Span<byte> buffer)
    {
        buffer.Clear();
        long offset = lba * IBlockDevice.SectorSize;
        if (offset < image.Length) image.AsSpan((int)offset, (int)Math.Min(buffer.Length, image.Length - offset)).CopyTo(buffer);
    }

    public void Write(long lba, ReadOnlySpan<byte> buffer) => throw new InvalidOperationException("Imagen de solo lectura.");
    public void Flush() { }
    public void Dispose() { }
}
