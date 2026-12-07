using System.Buffers.Binary;
using System.Text;

namespace Emu.Storage.Fat;

/// <summary>Entrada de directorio FAT (nombre 8.3).</summary>
public sealed record FatEntry(string Name, byte Attributes, int FirstCluster, uint Size)
{
    public bool IsDirectory => (Attributes & 0x10) != 0;

    /// <summary>Sector y desplazamiento de la entrada de directorio (para actualizarla).</summary>
    public long EntryLba { get; init; }
    public int EntryOffset { get; init; }
}

/// <summary>
/// Acceso a volúmenes FAT12/FAT16 desde el emulador: leer ficheros (las fuentes de EGA.CPI, CONFIG.SYS), y
/// escribir los que el emulador instala o ajusta (AUTOEXEC.BAT, CONFIG.SYS, 4DOS) creando directorios y
/// asignando clústeres. Pensado para el overlay con la máquina parada, no para uso concurrente con DOS.
/// </summary>
public sealed class FatVolume
{
    const int SectorSize = IBlockDevice.SectorSize;

    readonly IBlockDevice _disk;
    readonly long _start;
    readonly int _sectorsPerCluster, _reservedSectors, _fatCount, _rootEntries, _sectorsPerFat;
    readonly long _rootStart, _dataStart;
    readonly bool _isFat12;
    readonly int _clusterCount;
    byte[]? _fat;

    FatVolume(IBlockDevice disk, long start, ReadOnlySpan<byte> bpb)
    {
        _disk = disk;
        _start = start;
        _sectorsPerCluster = bpb[13];
        _reservedSectors = BinaryPrimitives.ReadUInt16LittleEndian(bpb[14..]);
        _fatCount = bpb[16];
        _rootEntries = BinaryPrimitives.ReadUInt16LittleEndian(bpb[17..]);
        _sectorsPerFat = BinaryPrimitives.ReadUInt16LittleEndian(bpb[22..]);
        long totalSectors = BinaryPrimitives.ReadUInt16LittleEndian(bpb[19..]);
        if (totalSectors == 0) totalSectors = BinaryPrimitives.ReadUInt32LittleEndian(bpb[32..]);

        _rootStart = start + _reservedSectors + _fatCount * _sectorsPerFat;
        int rootSectors = (_rootEntries * 32 + SectorSize - 1) / SectorSize;
        _dataStart = _rootStart + rootSectors;
        long clusters = (totalSectors - (_dataStart - start)) / _sectorsPerCluster;
        _isFat12 = clusters < 4085;
        _clusterCount = (int)clusters;
        VolumeLabel = Encoding.ASCII.GetString(bpb.Slice(43, 11)).TrimEnd();
    }

    public bool IsFat12 => _isFat12;
    public long PartitionStart => _start;
    public string VolumeLabel { get; }

    /// <summary>
    /// Abre el volumen: si el disco tiene MBR usa la primera partición FAT; si no, trata el sector 0 como
    /// sector de arranque (disquete). Devuelve null si no encuentra un FAT12/16 válido.
    /// </summary>
    public static FatVolume? Open(IBlockDevice disk)
    {
        var sector = new byte[SectorSize];
        disk.Read(0, sector);

        if (LooksLikeBpb(sector)) return new FatVolume(disk, 0, sector);

        if (sector[510] == 0x55 && sector[511] == 0xAA)
        {
            for (int i = 0; i < 4; i++)
            {
                var e = sector.AsSpan(0x1BE + i * 16, 16);
                if (e[4] is not (0x01 or 0x04 or 0x06 or 0x0E)) continue;
                long start = BinaryPrimitives.ReadUInt32LittleEndian(e[8..]);
                var boot = new byte[SectorSize];
                disk.Read(start, boot);
                if (LooksLikeBpb(boot)) return new FatVolume(disk, start, boot);
            }
        }
        return null;
    }

    static bool LooksLikeBpb(ReadOnlySpan<byte> s)
    {
        int bps = BinaryPrimitives.ReadUInt16LittleEndian(s[11..]);
        int spc = s[13];
        int reserved = BinaryPrimitives.ReadUInt16LittleEndian(s[14..]);
        int fats = s[16];
        return bps == 512 && spc != 0 && (spc & (spc - 1)) == 0 && reserved >= 1 && fats is 1 or 2
               && BinaryPrimitives.ReadUInt16LittleEndian(s[22..]) != 0;
    }

    /// <summary>Lista un directorio ("\" o "\DOS"). Devuelve null si no existe.</summary>
    public IReadOnlyList<FatEntry>? ListDirectory(string path)
    {
        var parts = SplitPath(path);
        List<FatEntry> current = ReadRoot();
        foreach (string part in parts)
        {
            var dir = current.FirstOrDefault(e => e.IsDirectory && e.Name.Equals(part, StringComparison.OrdinalIgnoreCase));
            if (dir is null) return null;
            current = ReadSubdirectory(dir.FirstCluster);
        }
        return current;
    }

    /// <summary>
    /// Reescribe un fichero existente dentro de los clústeres que ya tiene asignados (sin tocar la FAT)
    /// y actualiza su tamaño; si no cabe, lo reescribe con clústeres nuevos (<see cref="WriteFile"/>).
    /// Devuelve false si no existe o no hay espacio.
    /// </summary>
    public bool OverwriteFile(string path, ReadOnlySpan<byte> content)
    {
        var parts = SplitPath(path);
        if (parts.Length == 0) return false;
        var dir = ListDirectory(string.Join('\\', parts[..^1]));
        var entry = dir?.FirstOrDefault(e => !e.IsDirectory && e.Name.Equals(parts[^1], StringComparison.OrdinalIgnoreCase));
        if (entry is null || entry.FirstCluster < 2) return false;

        var chain = ClusterChain(entry.FirstCluster);
        int clusterBytes = _sectorsPerCluster * SectorSize;
        if (content.Length > chain.Count * clusterBytes) return WriteFile(path, content); // crece: clústeres nuevos

        var buffer = new byte[clusterBytes];
        for (int i = 0; i < chain.Count; i++)
        {
            Array.Clear(buffer);
            int offset = i * clusterBytes;
            if (offset < content.Length)
                content.Slice(offset, Math.Min(clusterBytes, content.Length - offset)).CopyTo(buffer);
            _disk.Write(ClusterLba(chain[i]), buffer);
        }

        var sector = new byte[SectorSize];
        _disk.Read(entry.EntryLba, sector);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(entry.EntryOffset + 28), (uint)content.Length);
        _disk.Write(entry.EntryLba, sector);
        _disk.Flush();
        return true;
    }

    #region Escritura con asignación de clústeres

    int ClusterBytes => _sectorsPerCluster * SectorSize;

    /// <summary>Bytes libres del volumen.</summary>
    public long FreeBytes
    {
        get
        {
            _fat ??= LoadFat();
            return (long)CountFree() * ClusterBytes;
        }
    }

    /// <summary>
    /// Crea o sustituye un fichero (el directorio padre debe existir). Devuelve false si no hay espacio,
    /// si el directorio padre no existe o está lleno (raíz), o si el nombre no es 8.3.
    /// </summary>
    public bool WriteFile(string path, ReadOnlySpan<byte> content)
    {
        var parts = SplitPath(path);
        if (parts.Length == 0 || ToShortName(parts[^1]) is not { } shortName) return false;
        string parent = string.Join('\\', parts[..^1]);
        var dir = ListDirectory(parent);
        if (dir is null) return false;
        var existing = dir.FirstOrDefault(e => e.Name.Equals(parts[^1], StringComparison.OrdinalIgnoreCase));
        if (existing is { IsDirectory: true }) return false;

        int needed = (content.Length + ClusterBytes - 1) / ClusterBytes;
        _fat ??= LoadFat();
        int available = CountFree() + (existing is { FirstCluster: >= 2 } ? ClusterChain(existing.FirstCluster).Count : 0);
        if (needed > available) return false;

        long entryLba;
        int entryOffset;
        if (existing != null)
        {
            if (existing.FirstCluster >= 2) FreeChain(existing.FirstCluster);
            (entryLba, entryOffset) = (existing.EntryLba, existing.EntryOffset);
        }
        else if (FindFreeEntry(parent) is { } slot)
        {
            (entryLba, entryOffset) = slot;
        }
        else return false;

        var chain = Allocate(needed);
        if (chain is null) return false;
        var buffer = new byte[ClusterBytes];
        for (int i = 0; i < chain.Count; i++)
        {
            Array.Clear(buffer);
            int offset = i * ClusterBytes;
            content.Slice(offset, Math.Min(ClusterBytes, content.Length - offset)).CopyTo(buffer);
            _disk.Write(ClusterLba(chain[i]), buffer);
        }
        WriteEntry(entryLba, entryOffset, shortName, 0x20, chain.Count > 0 ? chain[0] : 0, (uint)content.Length);
        FlushFat();
        return true;
    }

    /// <summary>Crea un directorio (y los que falten por encima). Devuelve false si no se puede.</summary>
    public bool CreateDirectory(string path)
    {
        var parts = SplitPath(path);
        for (int depth = 1; depth <= parts.Length; depth++)
        {
            string parent = string.Join('\\', parts[..(depth - 1)]);
            string name = parts[depth - 1];
            var dir = ListDirectory(parent);
            if (dir is null) return false;
            var existing = dir.FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                if (!existing.IsDirectory) return false;
                continue;
            }
            if (ToShortName(name) is not { } shortName) return false;
            if (FindFreeEntry(parent) is not { } slot) return false;
            if (Allocate(1) is not [int cluster]) return false;

            int parentCluster = depth == 1 ? 0 : ListDirectory(string.Join('\\', parts[..(depth - 2)]))!
                .First(e => e.Name.Equals(parts[depth - 2], StringComparison.OrdinalIgnoreCase)).FirstCluster;
            var data = new byte[ClusterBytes];
            WriteEntryBytes(data, 0, Encoding.ASCII.GetBytes(".          "), 0x10, cluster, 0);
            WriteEntryBytes(data, 32, Encoding.ASCII.GetBytes("..         "), 0x10, parentCluster, 0);
            _disk.Write(ClusterLba(cluster), data);
            WriteEntry(slot.Lba, slot.Offset, shortName, 0x10, cluster, 0);
            FlushFat();
        }
        return true;
    }

    /// <summary>Nombre 8.3 en el formato de la entrada de directorio (11 bytes, en mayúsculas), o null si no vale.</summary>
    static byte[]? ToShortName(string name)
    {
        name = name.ToUpperInvariant();
        int dot = name.IndexOf('.');
        string baseName = dot < 0 ? name : name[..dot], ext = dot < 0 ? "" : name[(dot + 1)..];
        if (baseName.Length is 0 or > 8 || ext.Length > 3 || ext.Contains('.')) return null;
        if ((baseName + ext).Any(c => c <= ' ' || c > '~' || "\"*+,/:;<=>?[\\]|".Contains(c))) return null;
        return Encoding.ASCII.GetBytes(baseName.PadRight(8) + ext.PadRight(3));
    }

    void WriteEntry(long lba, int offset, byte[] shortName, byte attributes, int firstCluster, uint size)
    {
        var sector = new byte[SectorSize];
        _disk.Read(lba, sector);
        WriteEntryBytes(sector, offset, shortName, attributes, firstCluster, size);
        _disk.Write(lba, sector);
    }

    static void WriteEntryBytes(Span<byte> data, int offset, byte[] shortName, byte attributes, int firstCluster, uint size)
    {
        var e = data.Slice(offset, 32);
        e.Clear();
        shortName.CopyTo(e);
        e[11] = attributes;
        var now = DateTime.Now;
        ushort time = (ushort)(now.Hour << 11 | now.Minute << 5 | now.Second / 2);
        ushort date = (ushort)(Math.Max(0, now.Year - 1980) << 9 | now.Month << 5 | now.Day);
        BinaryPrimitives.WriteUInt16LittleEndian(e[22..], time);
        BinaryPrimitives.WriteUInt16LittleEndian(e[24..], date);
        BinaryPrimitives.WriteUInt16LittleEndian(e[26..], (ushort)firstCluster);
        BinaryPrimitives.WriteUInt32LittleEndian(e[28..], size);
    }

    /// <summary>Primera entrada libre del directorio; en un subdirectorio lleno se añade un clúster.</summary>
    (long Lba, int Offset)? FindFreeEntry(string dirPath)
    {
        var parts = SplitPath(dirPath);
        var sectors = new List<long>();
        int lastCluster = 0;
        if (parts.Length == 0)
        {
            int rootSectors = (_rootEntries * 32 + SectorSize - 1) / SectorSize;
            for (int i = 0; i < rootSectors; i++) sectors.Add(_rootStart + i);
        }
        else
        {
            var parent = ListDirectory(string.Join('\\', parts[..^1]));
            var dir = parent?.FirstOrDefault(e => e.IsDirectory && e.Name.Equals(parts[^1], StringComparison.OrdinalIgnoreCase));
            if (dir is null) return null;
            foreach (int c in ClusterChain(dir.FirstCluster))
            {
                lastCluster = c;
                for (int s = 0; s < _sectorsPerCluster; s++) sectors.Add(ClusterLba(c) + s);
            }
        }

        var sector = new byte[SectorSize];
        foreach (long lba in sectors)
        {
            _disk.Read(lba, sector);
            for (int o = 0; o < SectorSize; o += 32)
                if (sector[o] is 0x00 or 0xE5) return (lba, o);
        }
        if (lastCluster == 0) return null; // raíz llena

        if (Allocate(1) is not [int added]) return null;
        SetFat(lastCluster, added);
        _disk.Write(ClusterLba(added), new byte[ClusterBytes]);
        FlushFat();
        return (ClusterLba(added), 0);
    }

    int CountFree()
    {
        int free = 0;
        for (int c = 2; c < _clusterCount + 2; c++) if (NextCluster(c) == 0) free++;
        return free;
    }

    /// <summary>Reserva <paramref name="count"/> clústeres libres encadenados (null si no hay bastantes).</summary>
    List<int>? Allocate(int count)
    {
        _fat ??= LoadFat();
        var chain = new List<int>(count);
        for (int c = 2; c < _clusterCount + 2 && chain.Count < count; c++)
            if (NextCluster(c) == 0) chain.Add(c);
        if (chain.Count < count) return null;
        for (int i = 0; i < chain.Count; i++) SetFat(chain[i], i + 1 < chain.Count ? chain[i + 1] : EndOfChain);
        return chain;
    }

    int EndOfChain => _isFat12 ? 0xFFF : 0xFFFF;

    void FreeChain(int first)
    {
        foreach (int c in ClusterChain(first)) SetFat(c, 0);
    }

    void SetFat(int cluster, int value)
    {
        _fat ??= LoadFat();
        if (!_isFat12)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(_fat.AsSpan(cluster * 2), (ushort)value);
            return;
        }
        int offset = cluster * 3 / 2;
        int v = BinaryPrimitives.ReadUInt16LittleEndian(_fat.AsSpan(offset));
        v = (cluster & 1) != 0 ? (v & 0x000F) | (value << 4) : (v & 0xF000) | (value & 0xFFF);
        BinaryPrimitives.WriteUInt16LittleEndian(_fat.AsSpan(offset), (ushort)v);
    }

    /// <summary>Escribe la FAT en memoria en todas sus copias.</summary>
    void FlushFat()
    {
        for (int i = 0; i < _fatCount; i++)
            for (int s = 0; s < _sectorsPerFat; s++)
                _disk.Write(_start + _reservedSectors + i * _sectorsPerFat + s, _fat!.AsSpan(s * SectorSize, SectorSize));
        _disk.Flush();
    }

    #endregion

    long ClusterLba(int cluster) => _dataStart + (long)(cluster - 2) * _sectorsPerCluster;

    List<int> ClusterChain(int first)
    {
        _fat ??= LoadFat();
        var chain = new List<int>();
        int end = _isFat12 ? 0xFF8 : 0xFFF8;
        for (int c = first; c >= 2 && c < end && chain.Count < 70000; c = NextCluster(c)) chain.Add(c);
        return chain;
    }

    List<FatEntry> ReadSubdirectory(int firstCluster)
    {
        var sectors = new List<long>();
        foreach (int c in ClusterChain(firstCluster))
            for (int s = 0; s < _sectorsPerCluster; s++) sectors.Add(ClusterLba(c) + s);
        var data = new byte[sectors.Count * SectorSize];
        for (int i = 0; i < sectors.Count; i++) _disk.Read(sectors[i], data.AsSpan(i * SectorSize, SectorSize));
        return ParseDirectory(data, sectors);
    }

    /// <summary>Lee un fichero completo ("\DOS\EGA.CPI"). Devuelve null si no existe.</summary>
    public byte[]? ReadFile(string path)
    {
        var parts = SplitPath(path);
        if (parts.Length == 0) return null;
        var dir = ListDirectory(string.Join('\\', parts[..^1]));
        var entry = dir?.FirstOrDefault(e => !e.IsDirectory && e.Name.Equals(parts[^1], StringComparison.OrdinalIgnoreCase));
        if (entry is null) return null;
        if (entry.Size == 0) return [];
        var data = ReadChain(entry.FirstCluster, entry.Size);
        return data.Length > entry.Size ? data[..(int)entry.Size] : data;
    }

    static string[] SplitPath(string path) =>
        path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);

    List<FatEntry> ReadRoot()
    {
        int rootSectors = (_rootEntries * 32 + SectorSize - 1) / SectorSize;
        var data = new byte[rootSectors * SectorSize];
        _disk.Read(_rootStart, data);
        return ParseDirectory(data, Enumerable.Range(0, rootSectors).Select(i => _rootStart + i).ToList());
    }

    /// <param name="sectorLbas">LBA de cada sector de <paramref name="data"/>, para localizar las entradas.</param>
    static List<FatEntry> ParseDirectory(byte[] data, IReadOnlyList<long> sectorLbas)
    {
        var result = new List<FatEntry>();
        for (int o = 0; o + 32 <= data.Length; o += 32)
        {
            if (data[o] == 0) break;
            if (data[o] == 0xE5) continue;
            byte attr = data[o + 11];
            if ((attr & 0x08) != 0) continue; // etiqueta de volumen o LFN
            string name = Encoding.Latin1.GetString(data, o, 8).TrimEnd();
            string ext = Encoding.Latin1.GetString(data, o + 8, 3).TrimEnd();
            if (name is "." or "..") continue;
            if (data[o] == 0x05) name = "å" + name[1..];
            result.Add(new FatEntry(ext.Length > 0 ? $"{name}.{ext}" : name, attr,
                BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(o + 26)),
                BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 28)))
            {
                EntryLba = sectorLbas[o / SectorSize],
                EntryOffset = o % SectorSize,
            });
        }
        return result;
    }

    byte[] ReadChain(int cluster, long maxBytes)
    {
        int clusterBytes = _sectorsPerCluster * SectorSize;
        var result = new MemoryStream();
        var buffer = new byte[clusterBytes];
        foreach (int c in ClusterChain(cluster))
        {
            if (result.Length >= maxBytes) break;
            _disk.Read(ClusterLba(c), buffer);
            result.Write(buffer);
        }
        return result.ToArray();
    }

    int NextCluster(int cluster)
    {
        if (!_isFat12) return BinaryPrimitives.ReadUInt16LittleEndian(_fat.AsSpan(cluster * 2));
        int v = BinaryPrimitives.ReadUInt16LittleEndian(_fat.AsSpan(cluster * 3 / 2));
        return (cluster & 1) != 0 ? v >> 4 : v & 0xFFF;
    }

    byte[] LoadFat()
    {
        var fat = new byte[_sectorsPerFat * SectorSize];
        _disk.Read(_start + _reservedSectors, fat);
        return fat;
    }
}
