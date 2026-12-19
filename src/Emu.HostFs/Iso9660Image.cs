using System.Text;

namespace Emu.HostFs;

/// <summary>Entrada de un directorio de un CD (ISO 9660).</summary>
public sealed record IsoEntry(string Name, bool IsDirectory, bool IsHidden, uint Extent, uint Size, DateTime Date);

/// <summary>
/// Imagen de CD-ROM en formato ISO 9660, de solo lectura: volumen principal, directorios y ficheros. Admite imágenes
/// .ISO (sectores de 2048 bytes), volcados en crudo .BIN de modo 1 (2352 bytes por sector, datos a partir del 16) y
/// hojas .CUE con pistas de datos y de audio (ver <see cref="CueSheet"/>); un CD solo de audio se ve como un volumen vacío.
/// Sin Joliet ni Rock Ridge: DOS solo ve los nombres ISO, igual que con MSCDEX.
/// </summary>
public sealed class Iso9660Image : IDisposable
{
    public const int SectorSize = 2048;

    public const int RawSectorSize = 2352;

    readonly Dictionary<string, FileStream> _files = new(StringComparer.OrdinalIgnoreCase);
    readonly List<CdExtent> _extents;
    readonly object _lock = new();
    readonly Dictionary<uint, List<IsoEntry>> _directories = new();

    public string Path { get; }
    public string VolumeLabel { get; }
    public uint VolumeSectors { get; }
    public IsoEntry Root { get; }
    public DateTime Created { get; }

    /// <summary>Nombres de los ficheros de copyright, resumen y bibliografía del descriptor principal (MSCDEX 1502h-1504h).</summary>
    public string CopyrightFile { get; }
    public string AbstractFile { get; }
    public string BibliographicFile { get; }

    /// <summary>Pistas del CD (una de datos en las imágenes .iso y .bin sueltas).</summary>
    public IReadOnlyList<CdTrack> Tracks { get; }

    /// <summary>Sectores del CD: donde empieza el final del disco (lead-out).</summary>
    public uint TotalSectors { get; }

    public bool HasAudio => Tracks.Any(t => t.IsAudio);

    Iso9660Image(string path, List<CdExtent> extents, IReadOnlyList<CdTrack> tracks, uint totalSectors)
    {
        Path = path;
        _extents = extents;
        Tracks = tracks;
        TotalSectors = totalSectors;
        VolumeLabel = CopyrightFile = AbstractFile = BibliographicFile = "";
        Created = File.GetLastWriteTime(path);
        Root = new IsoEntry("", true, false, 0, 0, Created);
        if (tracks.FirstOrDefault(t => !t.IsAudio) is not { } data)
        {
            VolumeSectors = totalSectors;
            return; // solo audio
        }

        byte[] pvd;
        try { pvd = ReadVolumeDescriptor(data.Start); }
        catch
        {
            Dispose(); // si no, el fichero que no valía se quedaría abierto
            throw;
        }
        VolumeLabel = Text(pvd, 40, 32);
        VolumeSectors = BitConverter.ToUInt32(pvd, 80);
        CopyrightFile = Text(pvd, 702, 37);
        AbstractFile = Text(pvd, 739, 37);
        BibliographicFile = Text(pvd, 776, 37);
        Root = ParseRecord(pvd.AsSpan(156, 34))!;
        Root = Root with { Name = "" };
        Created = Root.Date;
    }

    byte[] ReadVolumeDescriptor(uint start)
    {
        var pvd = new byte[SectorSize];
        for (uint s = start + 16; ; s++)
        {
            if (!ReadSector(s, pvd)) throw new InvalidDataException(T("No es una imagen ISO 9660: falta el descriptor de volumen principal."));
            if (pvd[1] != 'C' || pvd[2] != 'D' || pvd[3] != '0' || pvd[4] != '0' || pvd[5] != '1')
                throw new InvalidDataException(T("No es una imagen ISO 9660."));
            if (pvd[0] == 255) throw new InvalidDataException(T("La imagen ISO no tiene descriptor de volumen principal."));
            if (pvd[0] != 1) continue;
            if (ParseRecord(pvd.AsSpan(156, 34)) is null) throw new InvalidDataException(T("La imagen ISO no tiene directorio raíz."));
            return pvd;
        }
    }

    /// <summary>Abre una imagen. Lanza <see cref="InvalidDataException"/> si no es ISO 9660.</summary>
    public static Iso9660Image Open(string path)
    {
        // Un .bin con su .cue al lado se abre por la .cue: sin ella no se sabría dónde están las pistas de audio
        CueSheet? sheet = null;
        if (path.EndsWith(".cue", StringComparison.OrdinalIgnoreCase)) sheet = CueSheet.Load(path);
        else if (path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)
                 && System.IO.Path.ChangeExtension(path, ".cue") is var cue && File.Exists(cue))
        {
            try
            {
                var candidate = CueSheet.Load(cue);
                string full = System.IO.Path.GetFullPath(path);
                if (candidate.Extents.Any(e => string.Equals(System.IO.Path.GetFullPath(e.File), full, StringComparison.OrdinalIgnoreCase)))
                    (sheet, path) = (candidate, cue);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                // Una .cue que no vale no impide usar los datos del .bin
            }
        }

        List<CdExtent> extents;
        IReadOnlyList<CdTrack> tracks;
        uint total;
        if (sheet != null) (extents, tracks, total) = (sheet.Extents, sheet.Tracks, sheet.TotalSectors);
        else
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            // Volcado en crudo: cada sector empieza con el patrón de sincronismo 00 FF×10 00
            var head = new byte[16];
            int n = file.Read(head, 0, 16);
            bool raw = n == 16 && head[0] == 0 && head[11] == 0 && head.AsSpan(1, 10).ToArray().All(b => b == 0xFF);
            int size = raw ? RawSectorSize : SectorSize;
            total = (uint)(file.Length / size);
            extents = [new CdExtent(0, total, path, 0, size, raw ? head[15] == 2 ? 24 : 16 : 0, IsAudio: false, SwapBytes: false)];
            tracks = [new CdTrack(1, false, 0, total)];
        }
        return new Iso9660Image(path, extents, tracks, total);
    }

    /// <summary>Lee parte de un sector del CD. False si no está en ningún fichero (huecos entre pistas, fin del disco).</summary>
    bool ReadExtent(CdExtent extent, uint sector, int offset, Span<byte> buffer)
    {
        lock (_lock)
        {
            if (_disposed) return false;
            try
            {
                if (!_files.TryGetValue(extent.File, out var file))
                    _files[extent.File] = file = new FileStream(extent.File, FileMode.Open, FileAccess.Read, FileShare.Read);
                long at = extent.Offset + (long)(sector - extent.Start) * extent.SectorSize + offset;
                if (at + buffer.Length > file.Length) return false;
                file.Position = at;
                file.ReadExactly(buffer);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false; // el fichero ya no está: para el programa, un sector ilegible
            }
        }
    }

    CdExtent? Find(uint sector)
    {
        foreach (var e in _extents)
            if (sector >= e.Start && sector - e.Start < e.Count) return e;
        return null;
    }

    /// <summary>Lee 2352 bytes de sonido (588 muestras estéreo de 16 bits). False si el sector no es de audio.</summary>
    public bool ReadAudio(uint sector, Span<byte> buffer)
    {
        if (Find(sector) is not { IsAudio: true } extent || !ReadExtent(extent, sector, 0, buffer[..RawSectorSize])) return false;
        if (extent.SwapBytes)
            for (int i = 0; i < RawSectorSize; i += 2) (buffer[i], buffer[i + 1]) = (buffer[i + 1], buffer[i]);
        return true;
    }

    /// <summary>Lee un sector en crudo (2352 bytes); si la imagen solo guarda los datos, se rehacen el sincronismo y la cabecera.</summary>
    public bool ReadRaw(uint sector, Span<byte> buffer)
    {
        if (Find(sector) is not { } extent) return false;
        if (extent.IsAudio) return ReadAudio(sector, buffer);
        if (extent.SectorSize == RawSectorSize) return ReadExtent(extent, sector, 0, buffer[..RawSectorSize]);
        buffer[..RawSectorSize].Clear();
        buffer[1..11].Fill(0xFF);
        uint frames = sector + 150;
        static byte Bcd(uint v) => (byte)(v / 10 << 4 | v % 10);
        buffer[12] = Bcd(frames / (75 * 60));
        buffer[13] = Bcd(frames / 75 % 60);
        buffer[14] = Bcd(frames % 75);
        buffer[15] = 1;
        return ReadSector(sector, buffer[16..]);
    }

    /// <summary>Lee un sector lógico de 2048 bytes. Devuelve false si está fuera de la imagen.</summary>
    public bool ReadSector(uint sector, Span<byte> buffer)
    {
        return Find(sector) is { IsAudio: false } extent && ReadExtent(extent, sector, extent.DataOffset, buffer[..SectorSize]);
    }

    /// <summary>Lee <paramref name="count"/> bytes de un fichero a partir de <paramref name="position"/>.</summary>
    public int ReadFile(IsoEntry file, long position, Span<byte> buffer)
    {
        if (position >= file.Size) return 0;
        int total = (int)Math.Min(buffer.Length, file.Size - position);
        var sector = new byte[SectorSize];
        int done = 0;
        while (done < total)
        {
            long at = position + done;
            uint s = file.Extent + (uint)(at / SectorSize);
            int within = (int)(at % SectorSize);
            if (!ReadSector(s, sector)) break;
            int n = Math.Min(SectorSize - within, total - done);
            sector.AsSpan(within, n).CopyTo(buffer[done..]);
            done += n;
        }
        return done;
    }

    /// <summary>Entradas de un directorio (sin "." ni ".."), en el orden del disco.</summary>
    public IReadOnlyList<IsoEntry> List(IsoEntry directory)
    {
        lock (_directories)
        {
            if (_directories.TryGetValue(directory.Extent, out var cached)) return cached;
        }
        var result = new List<IsoEntry>();
        var sector = new byte[SectorSize];
        uint sectors = (directory.Size + SectorSize - 1) / SectorSize;
        for (uint s = 0; s < sectors; s++)
        {
            if (!ReadSector(directory.Extent + s, sector)) break;
            for (int p = 0; p < SectorSize;)
            {
                int length = sector[p];
                if (length == 0) break; // el resto del sector va vacío: los registros no lo cruzan
                if (p + length > SectorSize) break;
                var entry = ParseRecord(sector.AsSpan(p, length));
                if (entry is { Name.Length: > 0 } && entry.Name is not ("." or "..")) result.Add(entry);
                p += length;
            }
        }
        lock (_directories) _directories[directory.Extent] = result;
        return result;
    }

    static IsoEntry? ParseRecord(ReadOnlySpan<byte> r)
    {
        if (r.Length < 34) return null;
        uint extent = BitConverter.ToUInt32(r[2..]) + r[1];
        uint size = BitConverter.ToUInt32(r[10..]);
        byte flags = r[25];
        int nameLength = r[32];
        if (33 + nameLength > r.Length) return null;
        var rawName = r.Slice(33, nameLength);
        string name = nameLength == 1 && rawName[0] <= 1
            ? rawName[0] == 0 ? "." : ".."
            : Encoding.ASCII.GetString(rawName);
        int semicolon = name.IndexOf(';');
        if (semicolon >= 0) name = name[..semicolon];
        if (name.EndsWith('.') && name.Length > 1) name = name[..^1];
        return new IsoEntry(name, (flags & 0x02) != 0, (flags & 0x01) != 0, extent, size, RecordDate(r.Slice(18, 7)));
    }

    static DateTime RecordDate(ReadOnlySpan<byte> d)
    {
        try { return new DateTime(1900 + d[0], Math.Max((int)d[1], 1), Math.Max((int)d[2], 1), d[3], d[4], d[5]); }
        catch (ArgumentOutOfRangeException) { return new DateTime(1990, 1, 1); }
    }

    static string Text(byte[] data, int offset, int length) => Encoding.ASCII.GetString(data, offset, length).TrimEnd(' ', '\0');

    bool _disposed;

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            foreach (var file in _files.Values) file.Dispose();
            _files.Clear();
        }
    }
}
