using System.Buffers.Binary;

namespace Emu.Storage;

/// <summary>Operaciones sobre imágenes completas: crear discos nuevos y aplicar o descartar overlays.</summary>
public static class DiskMaintenance
{
    const int SectorSize = IBlockDevice.SectorSize;
    const int OverlayHeader = 16, OverlayRecord = 8 + SectorSize;

    /// <summary>Tamaños habituales de disco duro de la época (MB), para elegir al crear uno nuevo.</summary>
    /// <summary>
    /// Tamaños habituales de disco duro de la época (MB), para elegir al crear uno nuevo. Hasta 504 MB es CHS puro;
    /// por encima, traducción LBA asistida (DOS 6.22 llega a particiones de 2 GB; FDISK hace más de una en 4 GB).
    /// </summary>
    public static IReadOnlyList<int> CommonSizesMb { get; } = [20, 40, 80, 120, 250, 500, 1000, 2000, 4000];

    /// <summary>
    /// Crea una imagen de disco duro vacía (sin particionar) con la geometría del BIOS emulado: 63 sectores y 16
    /// cabezas hasta 504 MB, o las de la traducción LBA asistida por encima (<see cref="DiskGeometry.TranslatedHeads"/>).
    /// Máximo 1024 cilindros, el límite de INT 13h CHS (unos 8 GB con 255 cabezas). FDISK la particionará.
    /// </summary>
    public static DiskGeometry CreateBlankHardDisk(string path, int sizeMb)
    {
        if (File.Exists(path)) throw new IOException(T($"Ya existe {path}."));
        const int sectors = 63;
        int heads = DiskGeometry.TranslatedHeads(sizeMb * 1024L * 1024L / SectorSize);
        long bytesPerCylinder = (long)heads * sectors * SectorSize;
        int cylinders = (int)Math.Clamp(sizeMb * 1024L * 1024L / bytesPerCylinder, 20, 1024);
        var geometry = new DiskGeometry(cylinders, heads, sectors);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        file.SetLength(geometry.TotalSectors * SectorSize);
        return geometry;
    }

    /// <summary>
    /// ¿El disco duro arranca por sí mismo? MBR válido con una partición activa cuyo sector de arranque
    /// también es válido (es decir, ya está particionado y formateado con sistema).
    /// </summary>
    public static bool HasBootablePartition(IBlockDevice disk)
    {
        Span<byte> sector = stackalloc byte[SectorSize];
        disk.Read(0, sector);
        if (sector[510] != 0x55 || sector[511] != 0xAA) return false;
        for (int i = 0; i < 4; i++)
        {
            var entry = sector.Slice(0x1BE + i * 16, 16);
            if (entry[0] != 0x80 || entry[4] == 0) continue;
            long start = BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
            if (start == 0 || start >= disk.SectorCount) return false;
            Span<byte> boot = stackalloc byte[SectorSize];
            disk.Read(start, boot);
            return boot[510] == 0x55 && boot[511] == 0xAA && boot[0] is 0xEB or 0xE9;
        }
        return false;
    }

    /// <summary>Sectores modificados que guarda un overlay (0 si no existe).</summary>
    public static int OverlaySectors(string overlayPath)
    {
        if (!File.Exists(overlayPath)) return 0;
        long length = new FileInfo(overlayPath).Length;
        return length <= OverlayHeader ? 0 : (int)((length - OverlayHeader) / OverlayRecord);
    }

    /// <summary>
    /// Escribe en la imagen los sectores del overlay y borra el overlay. La imagen queda como la ve DOS.
    /// Devuelve el número de sectores escritos.
    /// </summary>
    public static int CommitOverlay(string imagePath, string overlayPath)
    {
        if (!File.Exists(overlayPath)) return 0;
        int written = 0;
        using (var overlay = new FileStream(overlayPath, FileMode.Open, FileAccess.Read))
        using (var image = new FileStream(imagePath, FileMode.Open, FileAccess.ReadWrite))
        {
            var header = new byte[OverlayHeader];
            overlay.ReadExactly(header);
            long baseSectors = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8));
            if (baseSectors != image.Length / SectorSize)
                throw new InvalidDataException(T("El overlay no corresponde a esta imagen (tamaño distinto)."));

            var record = new byte[OverlayRecord];
            while (overlay.Position + OverlayRecord <= overlay.Length)
            {
                overlay.ReadExactly(record);
                long lba = BinaryPrimitives.ReadInt64LittleEndian(record);
                image.Position = lba * SectorSize;
                image.Write(record, 8, SectorSize);
                written++;
            }
            image.Flush(flushToDisk: true);
        }
        File.Delete(overlayPath);
        return written;
    }

    /// <summary>Borra el overlay: la próxima vez la máquina verá la imagen original.</summary>
    public static void DiscardOverlay(string overlayPath)
    {
        if (File.Exists(overlayPath)) File.Delete(overlayPath);
    }
}
