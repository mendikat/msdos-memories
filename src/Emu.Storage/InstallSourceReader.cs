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
    /// <summary>Lee todo. Si un nombre se repite en varios discos se queda el último (en orden natural: Disk1, Disk2...).</summary>
    public static Dictionary<string, byte[]> Read(IReadOnlyList<string> sources)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (string source in sources)
        {
            if (Directory.Exists(source))
            {
                foreach (string f in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Order(Comparer<string>.Create(FloppySetImporter.NaturalCompare)))
                    Add(files, Path.GetFileName(f), File.ReadAllBytes(f));
            }
            else if (FloppySetImporter.IsArchive(source)) ReadArchive(source, files);
            else Add(files, Path.GetFileName(source), File.ReadAllBytes(source));
        }
        return files;
    }

    static void ReadArchive(string path, Dictionary<string, byte[]> files)
    {
        using var archive = ArchiveFactory.OpenArchive(path);
        foreach (var entry in archive.Entries.Where(e => !e.IsDirectory && e.Key != null)
                     .OrderBy(e => e.Key!, Comparer<string>.Create(FloppySetImporter.NaturalCompare)))
        {
            using var stream = entry.OpenEntryStream();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            string name = Path.GetFileName(entry.Key!.Replace('/', '\\'));
            if (FloppySetImporter.IsArchive(name))
            {
                string temp = Path.Combine(Path.GetTempPath(), $"emu-{Guid.NewGuid():N}{Path.GetExtension(name)}");
                try
                {
                    File.WriteAllBytes(temp, buffer.ToArray());
                    ReadArchive(temp, files);
                }
                finally { File.Delete(temp); }
            }
            else Add(files, name, buffer.ToArray());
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
