using Emu.Core.X86;
using Emu.HostFs;

namespace Emu.Machine.Dos;

/// <summary>
/// Redirector de red de DOS (INT 2Fh, AH=11h) implementado en el emulador: las unidades configuradas
/// (P:, R:...) se marcan en la CDS como unidades de red y DOS envía aquí sus operaciones de fichero.
/// Los parámetros llegan como en cualquier redirector real: nombres en el SDA, SFT en ES:DI, DTA actual
/// en el SDA. Formatos de DOS 3.1-6.22 (DosStructures traduce los desplazamientos; DOS 3.x no tiene apertura extendida).
/// </summary>
public sealed class NetworkRedirector
{
    // Desplazamientos dentro del SDA en DOS 4.0+ (DosStructures.SdaField los traduce para DOS 3.x)
    const uint SdaDta = 0x0C, SdaFn1 = 0x9E, SdaFn2 = 0x11E, SdaFoundEntry = 0x1B3, SdaFcbName = 0x22B,
               SdaSearchAttr = 0x24D, SdaOpenMode = 0x24E, SdaExtAction = 0x2DD, SdaExtAttr = 0x2DF, SdaExtMode = 0x2E1;

    // Desplazamientos dentro de una SFT (DOS 4.0+)
    const uint SftCount = 0x00, SftMode = 0x02, SftAttr = 0x04, SftDevInfo = 0x05, SftDriver = 0x07, SftHandle = 0x0B,
               SftTime = 0x0D, SftDate = 0x0F, SftSize = 0x11, SftPos = 0x15, SftRelCluster = 0x19, SftDirSector = 0x1B,
               SftDirIndex = 0x1F, SftName = 0x20;

    const ushort CdsNetwork = 0xC000; // unidad de red + física

    sealed class OpenFile(Stream stream, HostDrive drive)
    {
        public Stream Stream { get; } = stream;
        public HostDrive Drive { get; } = drive;
    }

    readonly PcMachine _m;
    readonly Dictionary<int, HostDrive> _drives = new();
    readonly Dictionary<ushort, OpenFile> _files = new();
    readonly Dictionary<ushort, List<HostEntry>> _searches = new();
    readonly Queue<ushort> _searchOrder = new();
    ushort _nextHandle = 1, _nextSearch = 1;
    DosStructures? _dos;

    public NetworkRedirector(PcMachine machine, IEnumerable<HostDrive> drives)
    {
        _m = machine;
        foreach (var d in drives) _drives[d.DriveIndex] = d;
    }

    /// <summary>Traza de las llamadas por la salida de error (variable de entorno EMU_TRACE_REDIRECTOR=1).</summary>
    static readonly bool Trace = Environment.GetEnvironmentVariable("EMU_TRACE_REDIRECTOR") == "1";

    public bool HasDrives => _drives.Count > 0;
    public IReadOnlyCollection<HostDrive> Drives => _drives.Values;

    /// <summary>Las unidades están ya marcadas en la CDS de DOS.</summary>
    public bool Installed { get; private set; }

    /// <summary>Último problema detectado (por ejemplo, LASTDRIVE insuficiente), para mostrarlo en la interfaz.</summary>
    public string? Problem { get; private set; }

    Cpu Cpu => _m.Cpu;

    /// <summary>Unidades de CD-ROM (MSCDEX las anuncia con INT 2Fh AX=15xxh).</summary>
    public IEnumerable<HostDrive> CdRomDrives => _drives.Values.Where(d => d.IsCdRom).OrderBy(d => d.Letter);

    /// <summary>Cambia el disco de un CD-ROM: los ficheros abiertos en él se cierran (como al sacar el disco).</summary>
    public void ChangeMedia(HostDrive drive, Iso9660Image? image)
    {
        _m.CdAudio.Stop();
        foreach (var (handle, file) in _files.Where(f => f.Value.Drive == drive).ToList())
        {
            file.Stream.Dispose();
            _files.Remove(handle);
        }
        _searches.Clear();
        _searchOrder.Clear();
        drive.SetImage(image);
    }

    /// <summary>
    /// Monta una unidad con DOS en marcha (sustituye a la que hubiera en esa letra). Se marca en la CDS en el siguiente
    /// sondeo (en un segundo como mucho). Llamar desde el hilo de emulación.
    /// </summary>
    public void AddDrive(HostDrive drive)
    {
        if (_drives.ContainsKey(drive.DriveIndex)) RemoveDrive(drive.Letter);
        _drives[drive.DriveIndex] = drive;
    }

    /// <summary>
    /// Desmonta una unidad con DOS en marcha: sus ficheros abiertos se cierran (como al sacar un disco) y la entrada
    /// de la CDS vuelve a ser una unidad no válida. Llamar desde el hilo de emulación.
    /// </summary>
    public bool RemoveDrive(char letter)
    {
        int index = char.ToUpperInvariant(letter) - 'A';
        if (!_drives.Remove(index, out var drive)) return false;
        foreach (var (handle, file) in _files.Where(f => f.Value.Drive == drive).ToList())
        {
            file.Stream.Dispose();
            _files.Remove(handle);
        }
        _searches.Clear();
        _searchOrder.Clear();
        if (drive.IsCdRom) drive.SetImage(null);
        if (_dos is { } dos && IsValid(dos) && index < dos.LastDrive)
        {
            uint e = dos.CdsEntry(index);
            for (uint i = 0; i < dos.CdsEntrySize; i++) W8(e + i, 0);
            W8(e, (byte)(index + 'A'));
            W8(e + 1, (byte)':');
            W8(e + 2, (byte)'\\');
            W16(e + 0x4F, 2); // flags 0: "unidad no válida" para DOS
        }
        if (_drives.Count == 0) Problem = null;
        return true;
    }

    /// <summary>Reinicio de la máquina: DOS se vuelve a cargar y los ficheros abiertos dejan de existir.</summary>
    public void Reset()
    {
        foreach (var f in _files.Values) f.Stream.Dispose();
        _files.Clear();
        _searches.Clear();
        _searchOrder.Clear();
        _dos = null;
        Installed = false;
    }

    #region Instalación

    /// <summary>
    /// Se llama periódicamente desde el tic del reloj. Cuando DOS ha creado su CDS, marca las unidades
    /// del anfitrión como unidades de red (y las vuelve a marcar si algo las sobrescribe).
    /// Devuelve true cuando hay que enganchar INT 2Fh: solo con el intérprete de órdenes ya en marcha,
    /// porque con DOS=HIGH el núcleo reescribe los vectores 20h-2Fh al pasar a la HMA al final de SYSINIT.
    /// </summary>
    public bool Poll(bool evenWithoutDrives = false)
    {
        if (_drives.Count == 0 && !evenWithoutDrives) return false;
        if (_dos is null || !IsValid(_dos))
        {
            _dos = DosStructures.Find(R8);
            if (_dos is null || !IsValid(_dos)) return false;
        }

        string? problem = null;
        foreach (var drive in _drives.Values)
        {
            if (drive.DriveIndex >= _dos.LastDrive)
            {
                problem = T($"{drive.Letter}: no disponible: DOS tiene LASTDRIVE={(char)('A' + _dos.LastDrive - 1)} (falta LASTDRIVE=Z en CONFIG.SYS)");
                continue;
            }
            EnsureCds(drive);
            Installed = true;
        }
        Problem = problem;
        return ShellRunning();
    }

    /// <summary>El proceso actual es el intérprete principal: un PSP válido que es su propio padre.</summary>
    bool ShellRunning()
    {
        ushort psp = R16(_dos!.Sda + 0x10);
        if (psp == 0) return false;
        uint p = (uint)psp << 4;
        return R8(p) == 0xCD && R8(p + 1) == 0x20 && R16(p + 0x16) == psp;
    }

    bool IsValid(DosStructures dos) =>
        dos.CdsTable != 0 && R8(dos.CdsEntry(0)) == 'A' && R8(dos.CdsEntry(0) + 1) == ':';

    void EnsureCds(HostDrive drive)
    {
        uint e = _dos!.CdsEntry(drive.DriveIndex);
        if (R16(e + 0x43) == CdsNetwork && R8(e) == drive.Letter && R8(e + 1) == ':') return;
        for (uint i = 0; i < _dos.CdsEntrySize; i++) W8(e + i, 0);
        W8(e, (byte)drive.Letter);
        W8(e + 1, (byte)':');
        W8(e + 2, (byte)'\\');
        W16(e + 0x43, CdsNetwork);
        W16(e + 0x49, 0xFFFF);
        W16(e + 0x4F, 2); // posición de la barra raíz
    }

    #endregion

    #region Despacho de INT 2Fh AH=11h

    /// <summary>
    /// Atiende INT 2Fh con AH=11h. Devuelve null si la petición no es para una unidad del anfitrión
    /// (se encadena al manejador anterior), 0 si ha ido bien o un código de error de DOS.
    /// </summary>
    public int? Handle()
    {
        if (_dos is null || !Installed) return null;
        byte function = Cpu.AL;
        if (Trace) Console.Error.WriteLine($"[2F] AX={Cpu.AX:X4} ES:DI={Cpu.ES:X4}:{Cpu.DI:X4} SS:SP={Cpu.SS:X4}:{Cpu.SP:X4} FN1='{ReadName(_dos!.SdaField(SdaFn1))}' SDA={_dos.Sda:X5}");
        try
        {
            switch (function)
            {
                case 0x06: case 0x07: case 0x08: case 0x09: case 0x0A: case 0x0B: case 0x21:
                {
                    uint sft = Linear(Cpu.ES, Cpu.DI);
                    ushort dev = R16(sft + SftDevInfo);
                    if ((dev & 0x8000) == 0 || !_drives.TryGetValue(dev & 0x3F, out var drive)) return null;
                    if (!drive.HasMedia) return DosError.NotReady;
                    return function switch
                    {
                        0x06 => Close(sft),
                        0x07 => Commit(sft),
                        0x08 => Read(sft),
                        0x09 => Write(sft, drive),
                        0x21 => SeekFromEnd(sft),
                        _ => 0, // bloqueos: siempre concedidos
                    };
                }
                case 0x0C:
                {
                    uint cds = Linear(Cpu.ES, Cpu.DI);
                    int index = R8(cds) - 'A';
                    if (!_drives.TryGetValue(index, out var drive)) return null;
                    return drive.HasMedia ? DiskSpace(drive) : DosError.NotReady;
                }
                case 0x1C:
                    return FindNext();
                case 0x01: case 0x03: case 0x05: case 0x0E: case 0x0F: case 0x11: case 0x13:
                case 0x16: case 0x17: case 0x1B: case 0x2E:
                {
                    string fn1 = ReadName(_dos!.SdaField(SdaFn1));
                    if (fn1.Length < 2 || fn1[1] != ':' || !_drives.TryGetValue(char.ToUpperInvariant(fn1[0]) - 'A', out var drive))
                        return null;
                    if (!drive.HasMedia) return DosError.NotReady; // CD-ROM sin disco
                    string path = fn1[2..];
                    return function switch
                    {
                        0x01 => RemoveDirectory(drive, path),
                        0x03 => MakeDirectory(drive, path),
                        0x05 => ChangeDirectory(drive, path),
                        0x0E => SetAttributes(drive, path),
                        0x0F => GetAttributes(drive, path),
                        0x11 => Rename(drive, path),
                        0x13 => Delete(drive, path),
                        0x16 => Open(drive, path),
                        0x17 => Create(drive, path),
                        0x1B => FindFirst(drive, path),
                        _ => ExtendedOpen(drive, path),
                    };
                }
                default:
                    return null;
            }
        }
        catch (UnauthorizedAccessException) { return DosError.AccessDenied; }
        catch (DirectoryNotFoundException) { return DosError.PathNotFound; }
        catch (FileNotFoundException) { return DosError.FileNotFound; }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) == 0x70) { return DosError.DiskFull; }
        catch (IOException) { return DosError.AccessDenied; }
    }

    #endregion

    #region Directorios y atributos

    int ChangeDirectory(HostDrive drive, string path)
    {
        var (entry, _) = drive.Resolve(path);
        return entry is { IsDirectory: true } ? 0 : DosError.PathNotFound;
    }

    int MakeDirectory(HostDrive drive, string path)
    {
        if (drive.ReadOnly) return DosError.AccessDenied;
        var (parent, name, error) = drive.ResolveParent(path);
        if (parent is null) return error;
        if (name.Length == 0 || drive.Find(parent, name) != null) return DosError.AccessDenied;
        Directory.CreateDirectory(HostDrive.NewHostPath(parent, name));
        return 0;
    }

    int RemoveDirectory(HostDrive drive, string path)
    {
        if (drive.ReadOnly) return DosError.AccessDenied;
        var (entry, _) = drive.Resolve(path);
        if (entry is not { IsDirectory: true }) return DosError.PathNotFound;
        if (Directory.EnumerateFileSystemEntries(entry.HostPath).Any()) return DosError.AccessDenied;
        Directory.Delete(entry.HostPath);
        return 0;
    }

    int GetAttributes(HostDrive drive, string path)
    {
        var (entry, error) = drive.Resolve(path);
        if (entry is null) return error;
        Cpu.AX = (ushort)entry.Attributes;
        Cpu.CX = DosNames.ToDosTime(entry.LastWrite);
        Cpu.DX = DosNames.ToDosDate(entry.LastWrite);
        uint size = (uint)Math.Min(entry.Size, uint.MaxValue);
        Cpu.BX = (ushort)(size >> 16);
        Cpu.DI = (ushort)size;
        return 0;
    }

    int SetAttributes(HostDrive drive, string path)
    {
        if (drive.ReadOnly) return DosError.AccessDenied;
        var (entry, error) = drive.Resolve(path);
        if (entry is null) return error;
        var dos = (DosAttributes)R16(StackParameter());
        var fa = File.GetAttributes(entry.HostPath) & ~(FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive);
        if ((dos & DosAttributes.ReadOnly) != 0) fa |= FileAttributes.ReadOnly;
        if ((dos & DosAttributes.Hidden) != 0) fa |= FileAttributes.Hidden;
        if ((dos & DosAttributes.System) != 0) fa |= FileAttributes.System;
        if ((dos & DosAttributes.Archive) != 0) fa |= FileAttributes.Archive;
        if (fa == 0) fa = FileAttributes.Normal;
        File.SetAttributes(entry.HostPath, fa);
        return 0;
    }

    int Rename(HostDrive drive, string path)
    {
        if (drive.ReadOnly) return DosError.AccessDenied;
        var (entry, error) = drive.Resolve(path);
        if (entry is null) return error;
        string fn2 = ReadName(_dos!.SdaField(SdaFn2));
        if (fn2.Length < 2 || char.ToUpperInvariant(fn2[0]) != drive.Letter) return DosError.AccessDenied;
        var (parent, name, err2) = drive.ResolveParent(fn2[2..]);
        if (parent is null) return err2;
        if (drive.Find(parent, name) != null) return DosError.AccessDenied;
        string target = HostDrive.NewHostPath(parent, name);
        if (entry.IsDirectory) Directory.Move(entry.HostPath, target);
        else File.Move(entry.HostPath, target);
        return 0;
    }

    int Delete(HostDrive drive, string path)
    {
        if (drive.ReadOnly) return DosError.AccessDenied;
        var (parent, _, error) = drive.ResolveParent(path);
        if (parent is null) return error;
        string template = ReadFcbTemplate();
        var matches = drive.List(parent)
            .Where(e => !e.IsDirectory && e.ShortName is not ("." or "..") && DosNames.MatchesTemplate(e.FcbName, template))
            .ToList();
        if (matches.Count == 0) return DosError.FileNotFound;
        int result = 0;
        foreach (var e in matches)
        {
            if ((e.Attributes & DosAttributes.ReadOnly) != 0) { result = DosError.AccessDenied; continue; }
            File.Delete(e.HostPath);
        }
        return result;
    }

    int DiskSpace(HostDrive drive)
    {
        const int sectorsPerCluster = 64, bytesPerSector = 512, clusterBytes = sectorsPerCluster * bytesPerSector;
        long total = 0, free = 0;
        if (drive.Image is { } cd) total = (long)cd.VolumeSectors * Iso9660Image.SectorSize; // CD: lleno
        else try
        {
            var info = new DriveInfo(Path.GetPathRoot(drive.Root)!);
            total = info.TotalSize;
            free = drive.ReadOnly ? 0 : info.AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // Unidad de red sin información: se informa de 0 libres
        }
        Cpu.AX = sectorsPerCluster;
        Cpu.BX = (ushort)Math.Clamp(total / clusterBytes, 1, 65534);
        Cpu.CX = bytesPerSector;
        Cpu.DX = (ushort)Math.Clamp(free / clusterBytes, 0, 65534);
        return 0;
    }

    #endregion

    #region Búsqueda (FindFirst / FindNext)

    int FindFirst(HostDrive drive, string path)
    {
        var (parent, _, error) = drive.ResolveParent(path);
        if (parent is null) return error;
        byte attr = R8(_dos!.SdaField(SdaSearchAttr));
        string template = ReadFcbTemplate();
        if (attr == (byte)DosAttributes.VolumeLabel)
        {
            // Solo los CD tienen etiqueta (la del volumen ISO); DIR la muestra como "El volumen de la unidad R es ..."
            if (drive.Image is not { VolumeLabel.Length: > 0 } cd || parent != drive.Root) return DosError.NoMoreFiles;
            string label = new string(cd.VolumeLabel.ToUpperInvariant().Where(c => c is > ' ' and < (char)127).Take(11).ToArray());
            if (label.Length == 0) return DosError.NoMoreFiles;
            string fcb = label.PadRight(11);
            var labelEntry = new HostEntry(fcb.Length > 8 ? fcb[..8].TrimEnd() + "." + fcb[8..].TrimEnd() : fcb.TrimEnd(),
                drive.Root, DosAttributes.VolumeLabel, 0, cd.Created);
            return StartSearch(drive, template, attr, [labelEntry]);
        }

        var allowed = (DosAttributes)attr;
        var matches = drive.List(parent)
            .Where(e => DosNames.MatchesTemplate(e.FcbName, template))
            .Where(e => (e.Attributes & (DosAttributes.Hidden | DosAttributes.System | DosAttributes.Directory) & ~allowed) == 0)
            .ToList();
        if (matches.Count == 0) return DosError.NoMoreFiles;
        return StartSearch(drive, template, attr, matches);
    }

    int StartSearch(HostDrive drive, string template, byte attr, List<HostEntry> matches)
    {
        ushort id = _nextSearch++;
        if (_nextSearch == 0) _nextSearch = 1;
        _searches[id] = matches;
        _searchOrder.Enqueue(id);
        while (_searchOrder.Count > 128) _searches.Remove(_searchOrder.Dequeue());

        uint dta = Far(_dos!.SdaField(SdaDta));
        W8(dta, (byte)(0x80 | drive.DriveIndex));
        WriteBytes(dta + 1, DosNames.CodePage.GetBytes(template));
        W8(dta + 0x0C, attr);
        W16(dta + 0x0D, 1);
        W16(dta + 0x0F, id);
        for (uint i = 0x11; i < 0x15; i++) W8(dta + i, 0);
        WriteFoundEntry(matches[0]);
        return 0;
    }

    int? FindNext()
    {
        uint dta = Far(_dos!.SdaField(SdaDta));
        byte drive = R8(dta);
        if ((drive & 0x80) == 0 || !_drives.ContainsKey(drive & 0x1F)) return null;
        ushort id = R16(dta + 0x0F);
        ushort index = R16(dta + 0x0D);
        if (!_searches.TryGetValue(id, out var matches) || index >= matches.Count) return DosError.NoMoreFiles;
        WriteFoundEntry(matches[index]);
        W16(dta + 0x0D, (ushort)(index + 1));
        return 0;
    }

    /// <summary>Entrada de directorio de 32 bytes del fichero encontrado (DOS la copia al DTA).</summary>
    void WriteFoundEntry(HostEntry e)
    {
        uint p = _dos!.SdaField(SdaFoundEntry);
        for (uint i = 0; i < 32; i++) W8(p + i, 0);
        WriteBytes(p, NameBytes(e.FcbName));
        W8(p + 0x0B, (byte)e.Attributes);
        W16(p + 0x16, DosNames.ToDosTime(e.LastWrite));
        W16(p + 0x18, DosNames.ToDosDate(e.LastWrite));
        W32(p + 0x1C, (uint)Math.Min(e.Size, uint.MaxValue));
    }

    #endregion

    #region Ficheros

    int Open(HostDrive drive, string path)
    {
        byte mode = R8(_dos!.SdaField(SdaOpenMode));
        var (entry, error) = drive.Resolve(path);
        if (entry is null) return error;
        if (entry.IsDirectory) return DosError.AccessDenied;
        return OpenEntry(drive, entry.HostPath, mode, truncate: false);
    }

    int Create(HostDrive drive, string path)
    {
        if (drive.ReadOnly) return DosError.AccessDenied;
        var (parent, name, error) = drive.ResolveParent(path);
        if (parent is null) return error;
        var existing = drive.Find(parent, name);
        if (existing is { IsDirectory: true }) return DosError.AccessDenied;
        if (existing != null && (existing.Attributes & DosAttributes.ReadOnly) != 0) return DosError.AccessDenied;
        string hostPath = existing?.HostPath ?? HostDrive.NewHostPath(parent, name);
        var attr = (DosAttributes)R16(StackParameter());
        return OpenEntry(drive, hostPath, 0x02, truncate: true, newAttributes: attr);
    }

    int ExtendedOpen(HostDrive drive, string path)
    {
        ushort action = R16(_dos!.SdaField(SdaExtAction));
        var attr = (DosAttributes)R16(_dos!.SdaField(SdaExtAttr));
        byte mode = (byte)R16(_dos!.SdaField(SdaExtMode));

        var (parent, name, error) = drive.ResolveParent(path);
        if (parent is null) return error;
        var existing = drive.Find(parent, name);
        if (existing is { IsDirectory: true }) return DosError.AccessDenied;

        int result;
        if (existing != null)
        {
            switch (action & 0x0F)
            {
                case 1: result = OpenEntry(drive, existing.HostPath, mode, truncate: false); Cpu.CX = 1; return result;
                case 2:
                    if (drive.ReadOnly) return DosError.AccessDenied;
                    result = OpenEntry(drive, existing.HostPath, mode, truncate: true); Cpu.CX = 3; return result;
                default: return DosError.FileExists;
            }
        }
        if ((action & 0xF0) == 0) return DosError.FileNotFound;
        if (drive.ReadOnly) return DosError.AccessDenied;
        result = OpenEntry(drive, HostDrive.NewHostPath(parent, name), mode, truncate: true, newAttributes: attr);
        Cpu.CX = 2;
        return result;
    }

    int OpenEntry(HostDrive drive, string hostPath, byte mode, bool truncate, DosAttributes? newAttributes = null)
    {
        int access = mode & 0x07;
        bool wantsWrite = access != 0 || truncate;
        if (wantsWrite && drive.ReadOnly) return DosError.AccessDenied;
        if (drive.IsCdRom) return OpenCdFile(drive, hostPath, mode);
        if (!truncate && access != 0 && File.Exists(hostPath) && (File.GetAttributes(hostPath) & FileAttributes.ReadOnly) != 0)
            return DosError.AccessDenied;

        var fileAccess = access switch { 0 when !truncate => FileAccess.Read, 1 => FileAccess.Write, _ => FileAccess.ReadWrite };
        var stream = new FileStream(hostPath, truncate ? FileMode.Create : FileMode.Open, fileAccess,
            FileShare.ReadWrite | FileShare.Delete);
        if (newAttributes is { } a && (a & (DosAttributes.Hidden | DosAttributes.System | DosAttributes.ReadOnly)) != 0)
        {
            var fa = File.GetAttributes(hostPath);
            if ((a & DosAttributes.Hidden) != 0) fa |= FileAttributes.Hidden;
            if ((a & DosAttributes.System) != 0) fa |= FileAttributes.System;
            File.SetAttributes(hostPath, fa); // solo lectura no se aplica: impediría escribir el fichero recién creado
        }

        ushort handle = AllocateHandle();
        _files[handle] = new OpenFile(stream, drive);

        uint sft = Linear(Cpu.ES, Cpu.DI);
        var info = new FileInfo(hostPath);
        W16(sft + SftMode, (ushort)(mode & 0x7F));
        W8(sft + SftAttr, (byte)HostDrive.ToAttributes(info.Attributes & ~FileAttributes.Directory));
        W16(sft + SftDevInfo, (ushort)(0x8040 | drive.DriveIndex));
        W32(sft + SftDriver, 0);
        W16(sft + SftHandle, handle);
        W16(sft + SftTime, DosNames.ToDosTime(info.LastWriteTime));
        W16(sft + SftDate, DosNames.ToDosDate(info.LastWriteTime));
        W32(sft + SftSize, (uint)Math.Min(stream.Length, uint.MaxValue));
        W32(sft + SftPos, 0);
        W16(sft + SftRelCluster, 0xFFFF);
        W32(sft + SftDirSector, 0);
        W8(sft + SftDirIndex, 0xFF);
        string shortName = drive.List(Path.GetDirectoryName(hostPath)!)
            .FirstOrDefault(e => string.Equals(e.HostPath, info.FullName, StringComparison.OrdinalIgnoreCase))?.ShortName
            ?? Path.GetFileName(hostPath).ToUpperInvariant();
        WriteBytes(sft + SftName, NameBytes(DosNames.ToFcb(shortName)));
        return 0;
    }

    /// <summary>Abre un fichero de un CD (solo lectura) y rellena la SFT con los datos de la imagen ISO.</summary>
    int OpenCdFile(HostDrive drive, string hostPath, byte mode)
    {
        var entry = drive.IsoEntryInfo(hostPath);
        if (entry is null) return DosError.FileNotFound;
        var stream = drive.OpenIsoFile(hostPath);
        ushort handle = AllocateHandle();
        _files[handle] = new OpenFile(stream, drive);

        uint sft = Linear(Cpu.ES, Cpu.DI);
        W16(sft + SftMode, (ushort)(mode & 0x7F));
        W8(sft + SftAttr, (byte)DosAttributes.ReadOnly);
        W16(sft + SftDevInfo, (ushort)(0x8040 | drive.DriveIndex));
        W32(sft + SftDriver, 0);
        W16(sft + SftHandle, handle);
        W16(sft + SftTime, DosNames.ToDosTime(entry.LastWrite));
        W16(sft + SftDate, DosNames.ToDosDate(entry.LastWrite));
        W32(sft + SftSize, (uint)Math.Min(stream.Length, uint.MaxValue));
        W32(sft + SftPos, 0);
        W16(sft + SftRelCluster, 0xFFFF);
        W32(sft + SftDirSector, 0);
        W8(sft + SftDirIndex, 0xFF);
        WriteBytes(sft + SftName, NameBytes(DosNames.ToFcb(entry.ShortName)));
        return 0;
    }

    ushort AllocateHandle()
    {
        while (_files.ContainsKey(_nextHandle) || _nextHandle == 0) _nextHandle++;
        return _nextHandle++;
    }

    OpenFile? FileOf(uint sft) => _files.GetValueOrDefault(R16(sft + SftHandle));

    int Close(uint sft)
    {
        ushort count = R16(sft + SftCount);
        if (count > 0) W16(sft + SftCount, --count);
        if (count == 0 && _files.Remove(R16(sft + SftHandle), out var file))
        {
            file.Stream.Dispose();
            // Bit 14 de dev_info: el programa fijó la fecha (INT 21h AX=5701h, p. ej. COPY): se aplica al cerrar
            if (file.Stream is FileStream fs && (R16(sft + SftDevInfo) & 0x4000) != 0)
                File.SetLastWriteTime(fs.Name, DosNames.FromDos(R16(sft + SftDate), R16(sft + SftTime)));
        }
        return 0;
    }

    int Commit(uint sft)
    {
        if (FileOf(sft)?.Stream is FileStream fs) fs.Flush(flushToDisk: true);
        return 0;
    }

    int Read(uint sft)
    {
        var file = FileOf(sft);
        if (file is null) return DosError.InvalidHandle;
        if (!file.Stream.CanRead) return DosError.AccessDenied;
        uint pos = R32(sft + SftPos);
        int count = Cpu.CX;
        var buffer = new byte[count];
        file.Stream.Position = pos;
        int total = 0;
        while (total < count)
        {
            int n = file.Stream.Read(buffer, total, count - total);
            if (n == 0) break;
            total += n;
        }
        WriteBytes(Far(_dos!.SdaField(SdaDta)), buffer.AsSpan(0, total));
        W32(sft + SftPos, pos + (uint)total);
        Cpu.CX = (ushort)total;
        return 0;
    }

    int Write(uint sft, HostDrive drive)
    {
        var file = FileOf(sft);
        if (file is null) return DosError.InvalidHandle;
        if (drive.ReadOnly || !file.Stream.CanWrite) return DosError.AccessDenied;
        uint pos = R32(sft + SftPos);
        int count = Cpu.CX;
        file.Stream.Position = pos;
        if (count == 0)
        {
            file.Stream.SetLength(pos); // escribir 0 bytes trunca el fichero
        }
        else
        {
            uint dta = Far(_dos!.SdaField(SdaDta));
            var buffer = new byte[count];
            for (int i = 0; i < count; i++) buffer[i] = R8(dta + (uint)i);
            file.Stream.Write(buffer);
        }
        W32(sft + SftPos, pos + (uint)count);
        W32(sft + SftSize, (uint)Math.Min(file.Stream.Length, uint.MaxValue));
        W16(sft + SftDevInfo, (ushort)(R16(sft + SftDevInfo) & ~0x40));
        Cpu.CX = (ushort)count;
        return 0;
    }

    int SeekFromEnd(uint sft)
    {
        var file = FileOf(sft);
        if (file is null) return DosError.InvalidHandle;
        long offset = (int)((uint)Cpu.CX << 16 | Cpu.DX);
        long position = Math.Max(0, file.Stream.Length + offset);
        W32(sft + SftPos, (uint)position);
        Cpu.DX = (ushort)(position >> 16);
        Cpu.AX = (ushort)position;
        return 0;
    }

    #endregion

    #region Memoria

    byte R8(uint a) => Cpu.PeekLinear(a);
    ushort R16(uint a) => (ushort)(R8(a) | R8(a + 1) << 8);
    uint R32(uint a) => (uint)(R16(a) | R16(a + 2) << 16);
    void W8(uint a, byte v) => Cpu.PokeLinear(a, v);
    void W16(uint a, ushort v) { W8(a, (byte)v); W8(a + 1, (byte)(v >> 8)); }
    void W32(uint a, uint v) { W16(a, (ushort)v); W16(a + 2, (ushort)(v >> 16)); }

    void WriteBytes(uint a, ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length; i++) W8(a + (uint)i, data[i]);
    }

    static uint Linear(ushort segment, ushort offset) => ((uint)segment << 4) + offset;

    uint Far(uint a)
    {
        uint far = R32(a);
        return ((far >> 16) << 4) + (far & 0xFFFF);
    }

    /// <summary>Primer parámetro apilado antes del INT 2Fh (tras IP, CS y FLAGS).</summary>
    uint StackParameter() => Linear(Cpu.SS, (ushort)(Cpu.SP + 6));

    string ReadName(uint a)
    {
        var bytes = new List<byte>();
        for (uint i = 0; i < 128; i++)
        {
            byte b = R8(a + i);
            if (b == 0) break;
            bytes.Add(b);
        }
        return DosNames.CodePage.GetString(bytes.ToArray());
    }

    /// <summary>Último componente del nombre en formato FCB (con comodines '?'), preparado por DOS en el SDA.</summary>
    string ReadFcbTemplate()
    {
        var bytes = new byte[11];
        for (uint i = 0; i < 11; i++) bytes[i] = R8(_dos!.SdaField(SdaFcbName) + i);
        return DosNames.CodePage.GetString(bytes);
    }

    static byte[] NameBytes(string fcb)
    {
        try { return DosNames.CodePage.GetBytes(fcb); }
        catch (System.Text.EncoderFallbackException) { return System.Text.Encoding.ASCII.GetBytes(fcb); }
    }

    #endregion
}
