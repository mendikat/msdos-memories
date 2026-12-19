namespace Emu.Storage;

/// <summary>Dispositivo de sectores de 512 bytes (imagen de disco duro o disquete).</summary>
public interface IBlockDevice : IDisposable
{
    const int SectorSize = 512;

    string Name { get; }
    long SectorCount { get; }
    bool IsReadOnly { get; }

    /// <summary>Lee <c>buffer.Length / 512</c> sectores a partir de <paramref name="lba"/>.</summary>
    void Read(long lba, Span<byte> buffer);

    void Write(long lba, ReadOnlySpan<byte> buffer);

    void Flush();
}

/// <summary>Qué hacer con las escrituras sobre una imagen.</summary>
public enum DiskWriteMode
{
    /// <summary>Los cambios van a un fichero .overlay junto a la imagen; el original no se toca.</summary>
    Overlay,

    /// <summary>Los cambios se escriben directamente en la imagen.</summary>
    WriteThrough,

    /// <summary>Los cambios se guardan en memoria y se pierden al cerrar.</summary>
    Discard,

    /// <summary>Disco protegido contra escritura.</summary>
    ReadOnly,
}

public static class DiskImage
{
    /// <summary>
    /// Abre una imagen con el modo de escritura indicado. En modo overlay el fichero de cambios va a
    /// <paramref name="overlayDirectory"/> (o junto a la imagen si es null).
    /// </summary>
    public static IBlockDevice Open(string path, DiskWriteMode mode, string? overlayDirectory = null)
    {
        if (mode == DiskWriteMode.WriteThrough) return new FileBlockDevice(path, writable: true);
        var file = new FileBlockDevice(path, writable: false);
        try
        {
            return mode switch
            {
                DiskWriteMode.ReadOnly => file,
                DiskWriteMode.Discard => new OverlayBlockDevice(file, overlayPath: null),
                _ => new OverlayBlockDevice(file, OverlayPathFor(path, overlayDirectory)),
            };
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>
    /// "F:\dos\hd622.img" → "hd622.img.overlay" junto a la imagen, o "hd622.img-1a2b3c4d.overlay" en
    /// <paramref name="overlayDirectory"/> (el sufijo distingue imágenes con el mismo nombre en carpetas distintas).
    /// </summary>
    public static string OverlayPathFor(string imagePath, string? overlayDirectory = null)
    {
        if (overlayDirectory is null) return imagePath + ".overlay";
        Directory.CreateDirectory(overlayDirectory);
        string full = Path.GetFullPath(imagePath).ToUpperInvariant();
        uint hash = 2166136261;
        foreach (char c in full) hash = (hash ^ c) * 16777619; // FNV-1a: estable entre ejecuciones
        return Path.Combine(overlayDirectory, $"{Path.GetFileName(imagePath)}-{hash:x8}.overlay");
    }
}

/// <summary>Imagen en un fichero plano (formato "raw", como las de DOSBox).</summary>
public sealed class FileBlockDevice : IBlockDevice
{
    readonly FileStream _file;

    public FileBlockDevice(string path, bool writable)
    {
        _file = new FileStream(path, FileMode.Open, writable ? FileAccess.ReadWrite : FileAccess.Read,
            writable ? FileShare.Read : FileShare.ReadWrite);
        Name = Path.GetFileName(path);
        IsReadOnly = !writable;
        SectorCount = _file.Length / IBlockDevice.SectorSize;
    }

    public string Name { get; }
    public long SectorCount { get; }
    public bool IsReadOnly { get; }

    public void Read(long lba, Span<byte> buffer)
    {
        CheckRange(lba, buffer.Length);
        _file.Position = lba * IBlockDevice.SectorSize;
        _file.ReadExactly(buffer);
    }

    public void Write(long lba, ReadOnlySpan<byte> buffer)
    {
        if (IsReadOnly) throw new IOException(T($"{Name} es de solo lectura."));
        CheckRange(lba, buffer.Length);
        _file.Position = lba * IBlockDevice.SectorSize;
        _file.Write(buffer);
    }

    public void Flush() => _file.Flush();

    public void Dispose() => _file.Dispose();

    void CheckRange(long lba, int length)
    {
        if (length % IBlockDevice.SectorSize != 0) throw new ArgumentException("Longitud no múltiplo de 512.");
        if (lba < 0 || lba + length / IBlockDevice.SectorSize > SectorCount)
            throw new ArgumentOutOfRangeException(nameof(lba), $"Sector {lba} fuera de {Name}.");
    }
}
