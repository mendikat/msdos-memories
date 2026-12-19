using System.IO.Compression;
using System.Text.Json;
using Emu.Core.Snapshots;
using Emu.HostFs;
using Emu.Storage;

namespace Emu.Machine.Snapshots;

/// <summary>Imagen de disco de una instantánea: su ruta y cómo se abrió.</summary>
public sealed record SnapshotDisk(string Path, DiskWriteMode Mode);

/// <summary>Carpeta del anfitrión montada como unidad.</summary>
public sealed record SnapshotFolder(char Letter, string Path, bool ReadOnly);

/// <summary>Unidad de CD-ROM y la ISO que tenía puesta.</summary>
public sealed record SnapshotCd(char Letter, string? Image);

/// <summary>Datos de una instantánea (info.json): lo necesario para volver a abrir discos y carpetas.</summary>
public sealed class SnapshotInfo
{
    public int Version { get; set; } = 1;
    public string BuildId { get; set; } = "";
    public DateTime Created { get; set; }
    public string Description { get; set; } = "";
    public string? Profile { get; set; }
    public SnapshotDisk? HardDisk { get; set; }
    public SnapshotDisk? Floppy { get; set; }
    public List<SnapshotFolder> Folders { get; set; } = [];
    public SnapshotCd? CdRom { get; set; }
}

/// <summary>Máquina recuperada de una instantánea, con los recursos que se abrieron para ella.</summary>
public sealed record LoadedSnapshot(PcMachine Machine, SnapshotInfo Info, IBlockDevice? HardDisk, IBlockDevice? Floppy,
    IReadOnlyList<HostDrive> Drives, string? Warning);

/// <summary>
/// Instantáneas de la máquina (como los "save states" de DOSBox): un ZIP con info.json, el estado completo de la
/// máquina (CPU, memoria, dispositivos y eventos programados, ver <see cref="ObjectGraph"/>) y los sectores
/// modificados de los discos con overlay, para que al cargarla el disco vuelva a estar como estaba. Las imágenes de
/// disco, las carpetas del anfitrión, la ISO del CD y los ficheros abiertos en ellas se vuelven a abrir al cargar.
/// </summary>
public static class MachineSnapshot
{
    public const string Extension = ".mdmsnap";
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>
    /// Guarda la máquina. Llamar desde el hilo de emulación (o con la máquina parada). <paramref name="thumbnail"/>:
    /// miniatura de la pantalla en PNG, para mostrarla al elegir instantánea (opcional).
    /// </summary>
    public static void Save(PcMachine machine, SnapshotInfo info, Stream output, byte[]? thumbnail = null)
    {
        info.BuildId = ObjectGraph.BuildId;
        info.Created = DateTime.Now;
        // Las unidades montadas ahora (pueden haberse montado o quitado en caliente después de arrancar)
        var drives = machine.Redirector?.Drives.ToList() ?? machine.Options.HostDrives.ToList();
        info.Folders = drives.Where(d => !d.IsCdRom).OrderBy(d => d.Letter).Select(d => new SnapshotFolder(d.Letter, d.Root, d.ReadOnly)).ToList();
        info.CdRom = drives.FirstOrDefault(d => d.IsCdRom) is { } cd ? new SnapshotCd(cd.Letter, cd.Image?.Path) : null;

        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        using (var stream = zip.CreateEntry("info.json", CompressionLevel.Fastest).Open())
            JsonSerializer.Serialize(stream, info, Json);
        using (var stream = zip.CreateEntry("machine.bin", CompressionLevel.Fastest).Open())
            ObjectGraph.Write(stream, machine, new SaveResolver(machine));
        WriteDisk(zip, "disk-hd.bin", machine.HardDisk.Media);
        WriteDisk(zip, "disk-fd.bin", machine.FloppyA.Media);
        if (thumbnail != null)
        {
            using var stream = zip.CreateEntry("thumb.png", CompressionLevel.NoCompression).Open();
            stream.Write(thumbnail);
        }
    }

    /// <summary>Miniatura PNG de la instantánea (null si no tiene).</summary>
    public static byte[]? ReadThumbnail(Stream input)
    {
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.GetEntry("thumb.png") is not { } entry) return null;
        using var stream = entry.Open();
        var data = new MemoryStream();
        stream.CopyTo(data);
        return data.ToArray();
    }

    static void WriteDisk(ZipArchive zip, string name, IBlockDevice? media)
    {
        if (media is not OverlayBlockDevice overlay) return;
        using var stream = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
        using var w = new BinaryWriter(stream);
        var changes = overlay.ExportChanges();
        w.Write(changes.Count);
        foreach (var (lba, data) in changes)
        {
            w.Write(lba);
            w.Write(data);
        }
    }

    /// <summary>Lee solo los datos de una instantánea (para listarlas).</summary>
    public static SnapshotInfo ReadInfo(Stream input)
    {
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        var entry = zip.GetEntry("info.json") ?? throw new InvalidDataException(T("No es una instantánea de MS-DOS Memories."));
        using var stream = entry.Open();
        return JsonSerializer.Deserialize<SnapshotInfo>(stream, Json) ?? throw new InvalidDataException(T("Instantánea vacía."));
    }

    /// <summary>
    /// Recupera una máquina. <paramref name="openDisk"/> abre una imagen (el llamador decide dónde van los overlays);
    /// si es un overlay, sus cambios se sustituyen por los de la instantánea.
    /// </summary>
    public static LoadedSnapshot Load(Stream input, Func<SnapshotDisk, IBlockDevice> openDisk)
    {
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        SnapshotInfo info;
        using (var stream = (zip.GetEntry("info.json") ?? throw new InvalidDataException(T("No es una instantánea de MS-DOS Memories."))).Open())
            info = JsonSerializer.Deserialize<SnapshotInfo>(stream, Json) ?? throw new InvalidDataException(T("Instantánea vacía."));
        if (info.BuildId != ObjectGraph.BuildId)
            throw new InvalidOperationException(T("La instantánea se guardó con otra versión del emulador y no se puede cargar con esta."));

        string? warning = null;
        IBlockDevice? hd = null, fd = null;
        var drives = new List<HostDrive>();
        try
        {
            if (info.HardDisk is { } hdInfo)
            {
                hd = openDisk(hdInfo);
                RestoreDisk(zip, "disk-hd.bin", hd);
                if (hd is not OverlayBlockDevice && hdInfo.Mode == DiskWriteMode.WriteThrough)
                    warning = T("El disco duro se escribe directamente: no ha vuelto a como estaba al guardar la instantánea.");
            }
            if (info.Floppy is { } fdInfo)
            {
                if (File.Exists(fdInfo.Path))
                {
                    fd = openDisk(fdInfo);
                    RestoreDisk(zip, "disk-fd.bin", fd);
                }
                else warning ??= T($"A: queda vacía: no existe {fdInfo.Path}");
            }
            foreach (var folder in info.Folders)
            {
                if (!Directory.Exists(folder.Path))
                    throw new DirectoryNotFoundException(T($"No existe la carpeta de {folder.Letter}: ({folder.Path})."));
                drives.Add(new HostDrive(folder.Letter, folder.Path, folder.ReadOnly));
            }
            if (info.CdRom is { } cd)
            {
                Iso9660Image? iso = null;
                if (cd.Image != null)
                {
                    try { iso = Iso9660Image.Open(cd.Image); }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        warning ??= T($"El CD-ROM queda vacío: no se pudo abrir {Path.GetFileName(cd.Image)}");
                    }
                }
                drives.Add(HostDrive.CdRom(cd.Letter, iso));
            }

            var resolver = new LoadResolver(hd, fd, drives);
            PcMachine machine;
            using (var stream = (zip.GetEntry("machine.bin") ?? throw new InvalidDataException(T("La instantánea está incompleta."))).Open())
                machine = (PcMachine)ObjectGraph.Read(stream, resolver);
            return new LoadedSnapshot(machine, info, hd, fd, drives, warning ?? resolver.Warning);
        }
        catch
        {
            hd?.Dispose();
            fd?.Dispose();
            foreach (var d in drives) d.SetImage(null);
            throw;
        }
    }

    static void RestoreDisk(ZipArchive zip, string name, IBlockDevice media)
    {
        if (media is not OverlayBlockDevice overlay) return;
        var changes = new List<(long, byte[])>();
        if (zip.GetEntry(name) is { } entry)
        {
            using var r = new BinaryReader(entry.Open());
            int count = r.ReadInt32();
            for (int i = 0; i < count; i++) changes.Add((r.ReadInt64(), r.ReadBytes(IBlockDevice.SectorSize)));
        }
        overlay.ImportChanges(changes);
    }

    sealed class SaveResolver(PcMachine machine) : ISnapshotResolver
    {
        public string? ExternalKey(object value) => value switch
        {
            IBlockDevice disk => ReferenceEquals(disk, machine.HardDisk.Media) ? "disk:hd"
                : ReferenceEquals(disk, machine.FloppyA.Media) ? "disk:fd" : "disk:none",
            HostDrive drive => $"drive:{drive.Letter}",
            Iso9660Image iso => (machine.Redirector?.Drives ?? machine.Options.HostDrives).FirstOrDefault(d => ReferenceEquals(d.Image, iso)) is { } owner
                ? $"iso:{owner.Letter}" : "iso:none",
            FileStream file => $"file:{(file.CanWrite ? 'w' : 'r')}:{file.Position}:{file.Name}",
            _ => null,
        };

        public object? Resolve(string key) => throw new NotSupportedException();
    }

    sealed class LoadResolver(IBlockDevice? hd, IBlockDevice? fd, List<HostDrive> drives) : ISnapshotResolver
    {
        public string? Warning { get; private set; }

        public string? ExternalKey(object value) => throw new NotSupportedException();

        public object? Resolve(string key)
        {
            string kind = key[..key.IndexOf(':')], rest = key[(key.IndexOf(':') + 1)..];
            switch (kind)
            {
                case "disk": return rest switch { "hd" => hd, "fd" => fd, _ => null };
                case "drive": return drives.FirstOrDefault(d => d.Letter == rest[0]);
                case "iso": return drives.FirstOrDefault(d => d.Letter == rest[0])?.Image;
                case "file":
                {
                    // w|r : posición : ruta (que puede tener ':')
                    bool write = rest[0] == 'w';
                    int second = rest.IndexOf(':', 2);
                    long position = long.Parse(rest[2..second]);
                    string path = rest[(second + 1)..];
                    try
                    {
                        var stream = new FileStream(path, FileMode.Open, write ? FileAccess.ReadWrite : FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        stream.Position = Math.Min(position, stream.Length);
                        return stream;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Warning ??= T($"No se pudo volver a abrir {Path.GetFileName(path)}: el programa lo verá vacío.");
                        return Stream.Null;
                    }
                }
                default: return null;
            }
        }
    }
}
