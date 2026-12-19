namespace Emu.HostFs;

/// <summary>Atributos de fichero de DOS.</summary>
[Flags]
public enum DosAttributes : byte
{
    None = 0,
    ReadOnly = 0x01,
    Hidden = 0x02,
    System = 0x04,
    VolumeLabel = 0x08,
    Directory = 0x10,
    Archive = 0x20,
}

/// <summary>Entrada de un directorio del anfitrión vista desde DOS.</summary>
public sealed record HostEntry(string ShortName, string HostPath, DosAttributes Attributes, long Size, DateTime LastWrite)
{
    public bool IsDirectory => (Attributes & DosAttributes.Directory) != 0;
    public string FcbName => DosNames.ToFcb(ShortName);
}

/// <summary>Códigos de error de DOS que devuelven las operaciones.</summary>
public static class DosError
{
    public const int FileNotFound = 2, PathNotFound = 3, AccessDenied = 5, InvalidHandle = 6,
                     NoMoreFiles = 0x12, FileExists = 0x50, WriteProtected = 0x13, NotReady = 0x15, DiskFull = 0x27;
}

/// <summary>
/// Carpeta del anfitrión (o imagen de CD-ROM) montada como unidad de DOS. Traduce rutas de DOS ("\SUB\FICHERO.TXT")
/// a rutas del anfitrión y genera nombres 8.3 estables para los nombres largos (MISDOC~1.TXT), siempre en el mismo
/// orden para que el mismo fichero tenga el mismo nombre corto entre llamadas. En un CD las rutas son virtuales
/// ("/DIR/FICHERO") dentro de la imagen ISO, y la unidad es de solo lectura.
/// </summary>
public sealed class HostDrive
{
    public HostDrive(char letter, string root, bool readOnly)
    {
        Letter = char.ToUpperInvariant(letter);
        Root = Path.GetFullPath(root);
        ReadOnly = readOnly;
    }

    HostDrive(char letter)
    {
        Letter = char.ToUpperInvariant(letter);
        Root = IsoRoot;
        ReadOnly = true;
        IsCdRom = true;
    }

    /// <summary>Unidad de CD-ROM (inicialmente vacía); la imagen se cambia con <see cref="SetImage"/>.</summary>
    public static HostDrive CdRom(char letter, Iso9660Image? image = null)
    {
        var drive = new HostDrive(letter);
        drive.SetImage(image);
        return drive;
    }

    const string IsoRoot = "/";

    public char Letter { get; }
    public string Root { get; }
    public bool ReadOnly { get; }
    public int DriveIndex => Letter - 'A';

    public bool IsCdRom { get; }
    public Iso9660Image? Image { get; private set; }
    public bool HasMedia => !IsCdRom || Image != null;

    /// <summary>El disco ha cambiado desde la última consulta (MSCDEX: "media changed").</summary>
    public bool MediaChanged { get; set; }

    readonly Dictionary<string, IsoEntry> _isoEntries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Cambia el disco del CD-ROM (null = expulsar). La imagen anterior se cierra.</summary>
    public void SetImage(Iso9660Image? image)
    {
        if (!IsCdRom) throw new InvalidOperationException(T("Solo las unidades de CD-ROM cambian de imagen."));
        lock (_isoEntries)
        {
            Image?.Dispose();
            Image = image;
            _isoEntries.Clear();
            if (image != null) _isoEntries[IsoRoot] = image.Root;
            MediaChanged = true;
        }
    }

    /// <summary>Lista un directorio del anfitrión con nombres cortos (incluye "." y ".." fuera de la raíz).</summary>
    public List<HostEntry> List(string hostDirectory)
    {
        if (IsCdRom) return ListIso(hostDirectory);

        var info = new DirectoryInfo(hostDirectory);
        var items = info.EnumerateFileSystemInfos()
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var names = ShortNames(items.Select(i => i.Name).ToList());

        var result = new List<HostEntry>();
        bool isRoot = string.Equals(Path.GetFullPath(hostDirectory).TrimEnd('\\'), Root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        if (!isRoot)
        {
            var parentTime = info.LastWriteTime;
            result.Add(new HostEntry(".", info.FullName, DosAttributes.Directory, 0, parentTime));
            result.Add(new HostEntry("..", info.Parent?.FullName ?? info.FullName, DosAttributes.Directory, 0, parentTime));
        }
        for (int i = 0; i < items.Count; i++) result.Add(ToEntry(names[i], items[i]));
        return result;
    }

    /// <summary>
    /// Nombres 8.3 para una lista de nombres del anfitrión: primero los que ya son 8.3 válidos (conservan su nombre),
    /// después los demás como BASE~N.EXT.
    /// </summary>
    static string[] ShortNames(IReadOnlyList<string> longNames)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new string?[longNames.Count];
        for (int i = 0; i < longNames.Count; i++)
        {
            string upper = longNames[i].ToUpperInvariant();
            if (DosNames.IsValid83(upper) && used.Add(upper)) names[i] = upper;
        }
        for (int i = 0; i < longNames.Count; i++)
        {
            if (names[i] != null) continue;
            string name = longNames[i];
            int dot = name.LastIndexOf('.');
            string baseName = DosNames.Sanitize(dot > 0 ? name[..dot] : name);
            string ext = dot > 0 ? DosNames.Sanitize(name[(dot + 1)..]) : "";
            if (ext.Length > 3) ext = ext[..3];
            if (baseName.Length == 0) baseName = "_";
            for (int n = 1; ; n++)
            {
                string suffix = "~" + n;
                string candidate = baseName[..Math.Min(baseName.Length, 8 - suffix.Length)] + suffix + (ext.Length > 0 ? "." + ext : "");
                if (used.Add(candidate)) { names[i] = candidate; break; }
            }
        }
        return names!;
    }

    #region CD-ROM (imagen ISO)

    static string IsoParent(string path)
    {
        int slash = path.TrimEnd('/').LastIndexOf('/');
        return slash <= 0 ? IsoRoot : path[..slash];
    }

    static string IsoCombine(string directory, string name) => directory.TrimEnd('/') + "/" + name;

    List<HostEntry> ListIso(string hostDirectory)
    {
        var image = Image;
        if (image is null) return [];
        IsoEntry? dir;
        lock (_isoEntries) _isoEntries.TryGetValue(hostDirectory, out dir);
        if (dir is not { IsDirectory: true }) return [];

        var items = image.List(dir).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var names = ShortNames(items.Select(e => e.Name).ToList());
        var result = new List<HostEntry>();
        if (hostDirectory != IsoRoot)
        {
            result.Add(new HostEntry(".", hostDirectory, DosAttributes.Directory, 0, dir.Date));
            result.Add(new HostEntry("..", IsoParent(hostDirectory), DosAttributes.Directory, 0, dir.Date));
        }
        lock (_isoEntries)
        {
            for (int i = 0; i < items.Count; i++)
            {
                var e = items[i];
                string path = IsoCombine(hostDirectory, e.Name);
                _isoEntries[path] = e;
                var attributes = e.IsDirectory ? DosAttributes.Directory : DosAttributes.ReadOnly;
                if (e.IsHidden) attributes |= DosAttributes.Hidden;
                result.Add(new HostEntry(names[i], path, attributes, e.IsDirectory ? 0 : e.Size, e.Date));
            }
        }
        return result;
    }

    /// <summary>Abre un fichero del CD para leerlo.</summary>
    public Stream OpenIsoFile(string hostPath)
    {
        IsoEntry? entry;
        lock (_isoEntries) _isoEntries.TryGetValue(hostPath, out entry);
        if (Image is not { } image || entry is null || entry.IsDirectory) throw new FileNotFoundException(hostPath);
        return new IsoFileStream(image, entry);
    }

    /// <summary>Entrada (nombre corto, tamaño, fecha) de un fichero del CD por su ruta virtual.</summary>
    public HostEntry? IsoEntryInfo(string hostPath) =>
        ListIso(IsoParent(hostPath)).FirstOrDefault(e => string.Equals(e.HostPath, hostPath, StringComparison.OrdinalIgnoreCase));

    /// <summary>Fichero de un CD abierto como <see cref="Stream"/> de solo lectura.</summary>
    sealed class IsoFileStream(Iso9660Image image, IsoEntry entry) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => entry.Size;
        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = image.ReadFile(entry, Position, buffer.AsSpan(offset, count));
            Position += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Position + offset,
            _ => Length + offset,
        };

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    #endregion

    static HostEntry ToEntry(string shortName, FileSystemInfo info)
    {
        var a = DosAttributes.None;
        var fa = info.Attributes;
        if ((fa & FileAttributes.Directory) != 0) a |= DosAttributes.Directory;
        if ((fa & FileAttributes.ReadOnly) != 0 && (fa & FileAttributes.Directory) == 0) a |= DosAttributes.ReadOnly;
        if ((fa & FileAttributes.Hidden) != 0) a |= DosAttributes.Hidden;
        if ((fa & FileAttributes.System) != 0) a |= DosAttributes.System;
        if ((fa & FileAttributes.Archive) != 0) a |= DosAttributes.Archive;
        long size = info is FileInfo f ? f.Length : 0;
        return new HostEntry(shortName, info.FullName, a, size, info.LastWriteTime);
    }

    /// <summary>Busca una entrada por su nombre corto (o largo) en un directorio del anfitrión.</summary>
    public HostEntry? Find(string hostDirectory, string dosName)
    {
        if (!IsCdRom && !Directory.Exists(hostDirectory)) return null;
        foreach (var e in List(hostDirectory))
        {
            if (e.ShortName is "." or "..") continue;
            if (string.Equals(e.ShortName, dosName, StringComparison.OrdinalIgnoreCase)) return e;
        }
        if (IsCdRom) return null;
        // Un nombre 8.3 escrito tal cual que coincide con el nombre real (sin generar)
        string direct = Path.Combine(hostDirectory, dosName);
        if (File.Exists(direct) || Directory.Exists(direct))
            return ToEntry(dosName, File.Exists(direct) ? new FileInfo(direct) : new DirectoryInfo(direct));
        return null;
    }

    /// <summary>
    /// Resuelve una ruta de DOS sin letra ("\SUB\FILE.TXT") a la ruta del anfitrión.
    /// Devuelve el directorio padre resuelto y el último componente (que puede no existir: crear/abrir).
    /// </summary>
    public (string? ParentHost, string LastName, int Error) ResolveParent(string dosPath)
    {
        var parts = dosPath.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        string current = Root;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            string part = parts[i];
            if (part == ".") continue;
            if (part == "..")
            {
                if (IsCdRom) current = IsoParent(current);
                else if (!string.Equals(current.TrimEnd('\\'), Root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    current = Path.GetDirectoryName(current)!;
                continue;
            }
            var entry = Find(current, part);
            if (entry is null || !entry.IsDirectory) return (null, "", DosError.PathNotFound);
            current = entry.HostPath;
        }
        return (current, parts.Length > 0 ? parts[^1] : "", 0);
    }

    /// <summary>Resuelve una ruta completa a una entrada existente.</summary>
    public (HostEntry? Entry, int Error) Resolve(string dosPath)
    {
        var (parent, last, error) = ResolveParent(dosPath);
        if (parent is null) return (null, error);
        if (last.Length == 0)
            return (new HostEntry("\\", Root, DosAttributes.Directory, 0, IsCdRom ? Image?.Created ?? default : Directory.GetLastWriteTime(Root)), 0);
        var entry = Find(parent, last);
        return entry is null ? (null, DosError.FileNotFound) : (entry, 0);
    }

    /// <summary>Ruta del anfitrión para crear un nombre nuevo de DOS en un directorio.</summary>
    public static string NewHostPath(string parentHost, string dosName) => Path.Combine(parentHost, dosName);

    public static DosAttributes ToAttributes(FileAttributes fa)
    {
        var a = DosAttributes.None;
        if ((fa & FileAttributes.ReadOnly) != 0) a |= DosAttributes.ReadOnly;
        if ((fa & FileAttributes.Hidden) != 0) a |= DosAttributes.Hidden;
        if ((fa & FileAttributes.System) != 0) a |= DosAttributes.System;
        if ((fa & FileAttributes.Archive) != 0) a |= DosAttributes.Archive;
        if ((fa & FileAttributes.Directory) != 0) a |= DosAttributes.Directory;
        return a;
    }
}
