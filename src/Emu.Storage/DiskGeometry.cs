namespace Emu.Storage;

/// <summary>Geometría CHS tal como la ve el BIOS (INT 13h).</summary>
public readonly record struct DiskGeometry(int Cylinders, int Heads, int SectorsPerTrack)
{
    public long TotalSectors => (long)Cylinders * Heads * SectorsPerTrack;

    /// <summary>Convierte CHS (sector empezando en 1) a LBA; null si está fuera de la geometría.</summary>
    public long? ToLba(int cylinder, int head, int sector)
    {
        if (sector < 1 || sector > SectorsPerTrack || head >= Heads || cylinder >= Cylinders) return null;
        return ((long)cylinder * Heads + head) * SectorsPerTrack + sector - 1;
    }

    /// <summary>Geometría de disquete según el tamaño de la imagen; null si no es un formato conocido.</summary>
    public static DiskGeometry? ForFloppy(long sizeBytes) => sizeBytes switch
    {
        163_840 => new(40, 1, 8),     // 160 KB
        184_320 => new(40, 1, 9),     // 180 KB
        327_680 => new(40, 2, 8),     // 320 KB
        368_640 => new(40, 2, 9),     // 360 KB
        737_280 => new(80, 2, 9),     // 720 KB
        1_228_800 => new(80, 2, 15),  // 1,2 MB
        1_474_560 => new(80, 2, 18),  // 1,44 MB
        1_720_320 => new(80, 2, 21),  // DMF 1,68 MB
        2_949_120 => new(80, 2, 36),  // 2,88 MB
        _ => null,
    };

    /// <summary>
    /// Cabezas lógicas de la traducción "LBA asistida" de las BIOS a partir de 1994: se dobla el número de cabezas
    /// hasta que los cilindros caben en 1024. Así DOS, que solo habla CHS, ve discos de hasta ~8 GB.
    /// </summary>
    public static int TranslatedHeads(long totalSectors)
    {
        const long perCylinder16 = 16 * 63;
        foreach (int heads in (int[])[16, 32, 64, 128])
            if (totalSectors <= 1024 * perCylinder16 * (heads / 16)) return heads;
        return 255;
    }

    /// <summary>
    /// Geometría de disco duro. Se toma de la tabla de particiones (CHS final de la primera entrada válida),
    /// que es lo que espera el sistema instalado; si no la hay, la de la traducción LBA asistida (16 cabezas y 63
    /// sectores hasta 504 MB; más cabezas en discos mayores).
    /// </summary>
    public static DiskGeometry ForHardDisk(IBlockDevice disk)
    {
        int heads = TranslatedHeads(disk.SectorCount), spt = 63;
        Span<byte> mbr = stackalloc byte[IBlockDevice.SectorSize];
        disk.Read(0, mbr);
        if (mbr[510] == 0x55 && mbr[511] == 0xAA)
        {
            for (int i = 0; i < 4; i++)
            {
                var e = mbr.Slice(0x1BE + i * 16, 16);
                if (e[4] == 0) continue;
                int endHead = e[5];
                int endSector = e[6] & 0x3F;
                if (endSector > 0)
                {
                    heads = endHead + 1;
                    spt = endSector;
                    break;
                }
            }
        }
        int cylinders = (int)Math.Min(1024, disk.SectorCount / (heads * spt));
        return new DiskGeometry(Math.Max(1, cylinders), heads, spt);
    }
}
