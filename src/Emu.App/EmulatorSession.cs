using System.IO;
using Emu.Config;
using Emu.Core.X86;
using Emu.HostFs;
using Emu.Machine;
using Emu.Machine.Dos;
using Emu.Machine.Snapshots;
using Emu.Machine.Video;
using Emu.Storage;

namespace Emu.App;

/// <summary>Una máquina en marcha creada a partir de la configuración (perfil activo).</summary>
sealed class EmulatorSession : IDisposable
{
    readonly EmulatorConfig _config;
    readonly string _overlayDir;

    EmulatorSession(EmulatorConfig config, string dataDir, MachineRunner runner, string description, string? warning)
    {
        _config = config;
        _overlayDir = Path.Combine(dataDir, "overlays");
        _dataDir = dataDir;
        Runner = runner;
        Description = description;
        Warning = warning;
    }

    public MachineRunner Runner { get; }
    public PcMachine Machine => Runner.Machine;
    public string Description { get; }
    public string? Warning { get; }

    /// <summary>Ruta de la imagen insertada en A: (null si está vacía).</summary>
    public string? FloppyPath { get; private set; }

    /// <summary>
    /// El perfil pedía arrancar desde disquete pero C: ya arranca por sí mismo: la instalación terminó
    /// y no se ha insertado el disco 1. La ventana debe desactivar la opción en el perfil.
    /// </summary>
    public bool InstallationFinished { get; private set; }

    /// <summary>Unidad de CD-ROM (null si está desactivada).</summary>
    public HostDrive? CdDrive { get; private set; }

    /// <summary>
    /// Cambia el disco del CD-ROM (null = expulsar). La imagen se abre aquí (lanza si no es ISO 9660); el cambio se
    /// hace en el hilo de emulación y los ficheros abiertos en el CD se cierran, como al sacar el disco.
    /// </summary>
    public void InsertCd(string? path)
    {
        if (CdDrive is not { } cd) throw new InvalidOperationException(T("El CD-ROM está desactivado."));
        var image = path is null ? null : Iso9660Image.Open(path);
        Runner.Post(m => m.Redirector?.ChangeMedia(cd, image));
    }

    /// <summary>
    /// Abre una unidad de <see cref="EmulatorConfig.Mounts"/>: una carpeta, o un archivo comprimido que se extrae
    /// (o se reutiliza la copia ya extraída). Lanza si no existe o no se puede extraer (ver <see cref="IsMountError"/>).
    /// </summary>
    public static HostDrive OpenMount(DriveMount mount, string dataDir)
    {
        if (mount.IsArchive)
        {
            try { return new HostDrive(mount.Letter, ArchiveDrive.Prepare(mount.Path, ArchiveCache(dataDir)), mount.ReadOnly); }
            catch (Exception ex) when (IsMountError(ex) && ex is not IOException)
            {
                throw new IOException(T($"no se pudo extraer {Path.GetFileName(mount.Path)} ({ex.Message})"), ex);
            }
        }
        if (!Directory.Exists(mount.Path)) throw new DirectoryNotFoundException(T($"no existe {mount.Path}"));
        return new HostDrive(mount.Letter, mount.Path, mount.ReadOnly);
    }

    public static bool IsMountError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException
        || ex.GetType().Namespace?.StartsWith("SharpCompress") == true;

    readonly string _dataDir;

    /// <summary>
    /// Monta (o sustituye) una unidad con la máquina en marcha. La extracción, si es un zip, se hace aquí; DOS la ve en
    /// un segundo como mucho. Lanza si no se puede abrir.
    /// </summary>
    public void Mount(DriveMount mount)
    {
        var drive = OpenMount(mount, _dataDir);
        Runner.Post(m => m.Redirector?.AddDrive(drive));
    }

    /// <summary>Quita una unidad con la máquina en marcha (sus ficheros abiertos se cierran).</summary>
    public void Unmount(char letter) => Runner.Post(m => m.Redirector?.RemoveDrive(letter));

    /// <summary>Espera a que el hilo de emulación haya procesado lo enviado antes (p. ej. un <see cref="Unmount"/>).</summary>
    public Task Sync()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Runner.Post(_ => done.SetResult());
        return done.Task;
    }

    /// <summary>Se puede montar en caliente: hay redirector (no lo hay en instantáneas de versiones anteriores).</summary>
    public bool CanHotMount => Machine.Redirector != null;

    public string? HardDiskPath { get; private set; }

    /// <summary>Fichero de cambios del disco duro (solo en modo overlay).</summary>
    public string? OverlayPath => HardDiskPath != null && _config.WriteMode == DiskWriteMode.Overlay
        ? DiskImage.OverlayPathFor(HardDiskPath, _overlayDir)
        : null;

    public static EmulatorSession Start(EmulatorConfig config, string dataDir)
    {
        var profile = config.Active ?? throw new InvalidOperationException(T($"No existe la versión '{config.ActiveProfile}'."));
        string overlayDir = Path.Combine(dataDir, "overlays");

        var cpu = config.Machine.Cpu;
        string? warning = null;
        if (config.Ports.Com1.Mode == SerialMode.Mouse && config.Ports.Com2.Mode == SerialMode.Mouse)
            throw new InvalidOperationException(T("Solo puede haber un ratón serie: cambia COM1 o COM2 en el menú Puertos."));
        if (cpu > CpuModel.I80486)
        {
            warning = T($"{cpu} no está disponible: se usa un 80486.");
            cpu = CpuModel.I80486;
        }

        // La Tandy tiene su sonido en los puertos del DMA de 16 bits: una SB16 no podría usarlo
        var blasterModel = config.Sound.BlasterModel;
        if (config.Display.Adapter == Emu.Core.VideoAdapter.Tandy && blasterModel == Emu.Core.SoundBlasterModel.Sb16)
        {
            blasterModel = Emu.Core.SoundBlasterModel.SbPro2;
            if (config.Sound.SoundBlaster) warning ??= T("Con la Tandy no hay DMA de 16 bits: la Sound Blaster 16 funciona como una Pro 2.");
        }

        // Los puertos del canal 5 son los del sonido de la Tandy: la Gravis Ultrasound pasa a uno de 8 bits
        int gusDma = config.Sound.GusDma;
        if (config.Display.Adapter == Emu.Core.VideoAdapter.Tandy && gusDma == 5)
        {
            gusDma = config.Sound.SoundBlaster && config.Sound.BlasterDma == 3 ? 1 : 3;
            if (config.Sound.Gus) warning ??= T($"Con la Tandy no hay DMA 5: la Gravis Ultrasound usa el {gusDma}.");
        }

        IBlockDevice? hd = null, fd = null;
        string? floppyPath = null;
        bool installationFinished = false;
        try
        {
            if (profile.HardDisk is { } hdPath) hd = DiskImage.Open(hdPath, config.WriteMode, overlayDir);
            if (profile.BootFromFloppy && profile.Floppies.FirstOrDefault() is { } first)
            {
                if (hd != null && DiskMaintenance.HasBootablePartition(hd))
                {
                    installationFinished = true; // C: ya arranca: no se vuelve a meter el disco 1
                }
                else
                {
                    fd = DiskImage.Open(first, DiskWriteMode.Discard, overlayDir); // los discos de instalación no se modifican
                    floppyPath = first;
                }
            }

            // Unidades del anfitrión: las carpetas que no existen se omiten con un aviso
            var drives = new List<HostDrive>();
            foreach (var mount in config.Mounts)
            {
                try { drives.Add(OpenMount(mount, dataDir)); }
                catch (Exception ex) when (IsMountError(ex))
                {
                    warning ??= T($"{char.ToUpperInvariant(mount.Letter)}: no se monta: {ex.Message}");
                }
            }
            // CD-ROM: la unidad existe siempre (aunque esté vacía) para poder cambiar de disco en marcha
            HostDrive? cdDrive = null;
            if (config.CdRom.Enabled)
            {
                Iso9660Image? iso = null;
                if (config.CdRom.Image is { } isoPath)
                {
                    try { iso = Iso9660Image.Open(isoPath); }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        warning ??= T($"CD-ROM vacío: no se pudo abrir {Path.GetFileName(isoPath)} ({ex.Message})");
                    }
                }
                cdDrive = HostDrive.CdRom(config.CdRom.ResolveLetter(config.Mounts.Select(m => m.Letter)), iso);
                drives.Add(cdDrive);
            }
            // DOS necesita LASTDRIVE ≥ la letra de cada unidad: se pone Z siempre, para poder montar en caliente
            // cualquier letra. Se ajusta en el overlay (la imagen original no cambia). Se mira si se ha metido el disquete y
            // no el perfil: en el primer arranque tras instalar, el perfil aún dice «desde disquete» pero ya arranca C:.
            if (hd != null && fd == null)
            {
                if (config.WriteMode is DiskWriteMode.Overlay or DiskWriteMode.Discard)
                {
                    try { ConfigSysPatcher.EnsureLastDrive(hd, 'Z'); }
                    catch (InvalidOperationException ex) { if (drives.Count > 0) warning ??= ex.Message; }
                }
                else if (drives.Count > 0)
                {
                    warning ??= T("Con escritura directa no se modifica CONFIG.SYS: añade LASTDRIVE=Z para usar las unidades del anfitrión.");
                }
            }

            // 4DOS y AUTOEXEC.BAT: también en el overlay; con escritura directa no se toca la imagen
            if (hd != null && fd == null && config.WriteMode is DiskWriteMode.Overlay or DiskWriteMode.Discard)
            {
                bool use4Dos = config.Machine.Use4Dos;
                try
                {
                    FourDosInstaller.Apply(hd, Path.Combine(AppContext.BaseDirectory, "4dos"), use4Dos);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException)
                {
                    warning ??= ex.Message;
                    use4Dos = false;
                }
                if (config.CdRom.Enabled)
                {
                    try { DosTools.InstallCdPlay(hd); } // CDPLAY.COM, para oír CD de audio sin un programa aparte
                    catch (IOException ex) { warning ??= ex.Message; }
                }
                try
                {
                    AutoexecPatcher.RemoveDoskey(hd); // la cargaban versiones anteriores; 4DOS ya tiene historial
                    var sound = config.Sound;
                    AutoexecPatcher.SetBlaster(hd, sound.SoundBlaster ? AutoexecPatcher.BlasterLine(sound.BlasterPort, sound.BlasterIrq, sound.BlasterDma, blasterModel, sound.BlasterHighDma, sound.Mpu401) : null);
                    AutoexecPatcher.SetUltrasnd(hd, sound.Gus ? AutoexecPatcher.UltrasndLine(sound.GusPort, sound.GusIrq, gusDma) : null);
                }
                catch (IOException ex) { warning ??= T($"No se pudo ajustar AUTOEXEC.BAT: {ex.Message}"); }
            }

            var fonts = FontSet.Load(new[] { hd, fd }.OfType<IBlockDevice>(), Path.Combine(dataDir, "fonts"));
            var machine = new PcMachine(new MachineOptions
            {
                Cpu = cpu,
                CyclesPerMs = config.Machine.CyclesPerMs,
                MemoryMB = config.Machine.MemoryMB,
                HardDisk = hd,
                FloppyA = fd,
                Fonts = fonts,
                HostDrives = drives,
                SoundBlaster = config.Sound.SoundBlaster,
                BlasterPort = config.Sound.BlasterPort,
                BlasterIrq = config.Sound.BlasterIrq,
                BlasterDma = config.Sound.BlasterDma,
                BlasterModel = blasterModel,
                BlasterHighDma = config.Sound.BlasterHighDma,
                Adlib = config.Sound.Adlib,
                Mpu401 = config.Sound.Mpu401,
                Gus = config.Sound.Gus,
                GusPort = config.Sound.GusPort,
                GusIrq = config.Sound.GusIrq,
                GusDma = gusDma,
                Video = config.Display.Adapter,
                GamePort = config.Input.GamePort,
                Com1 = Serial(config.Ports.Com1),
                Com2 = Serial(config.Ports.Com2),
                Lpt1 = config.Ports.Lpt1 switch
                {
                    ParallelMode.Printer => Emu.Hardware.ParallelDevice.Printer,
                    ParallelMode.Covox => Emu.Hardware.ParallelDevice.Covox,
                    ParallelMode.DisneySoundSource => Emu.Hardware.ParallelDevice.DisneySoundSource,
                    _ => null,
                },
                Ipx = config.Network.Mode switch
                {
                    NetworkMode.Host => new Emu.Machine.Network.IpxOptions(Server: true, Port: config.Network.Port),
                    NetworkMode.Join => new Emu.Machine.Network.IpxOptions(Server: false, config.Network.Host, config.Network.Port),
                    _ => null,
                },
                PrintFolder = config.Ports.ResolvePrintFolder(),
                PrintFormat = config.Ports.PrintOutput switch
                {
                    PrintOutput.Text => Emu.Machine.Printing.PrintFormat.Text,
                    PrintOutput.Raw => Emu.Machine.Printing.PrintFormat.Raw,
                    _ => Emu.Machine.Printing.PrintFormat.Pdf,
                },
            });

            string memory = cpu <= CpuModel.I80186 ? "640 KB" : $"{machine.Memory.RamSize / (1024 * 1024)} MB";
            string cpuName = cpu.ToString().TrimStart('I');
            string video = config.Display.Adapter == Emu.Core.VideoAdapter.Svga ? "" : $" · {config.Display.Adapter.ToString().ToUpperInvariant()}";
            string description = T($"{profile.DisplayName} · {cpuName} · {memory}{video} · fuente {fonts.Source}");
            var session = new EmulatorSession(config, dataDir, new MachineRunner(machine), description, warning)
            {
                FloppyPath = floppyPath,
                _floppyMode = DiskWriteMode.Discard,
                InstallationFinished = installationFinished,
                CdDrive = cdDrive,
                HardDiskPath = profile.HardDisk,
            };
            if (Environment.GetEnvironmentVariable("EMU_AUTOTYPE") is { Length: > 0 } autoType) AutoType(machine, autoType);
            session.Runner.Start();
            return session;
        }
        catch
        {
            hd?.Dispose();
            fd?.Dispose();
            throw;
        }
    }

    static SerialOptions Serial(SerialPortConfig port) => new(port.Mode switch
    {
        SerialMode.None => SerialKind.Absent,
        SerialMode.Mouse => SerialKind.Mouse,
        SerialMode.Modem => SerialKind.Modem,
        SerialMode.NullModem => SerialKind.NullModem,
        _ => SerialKind.Empty,
    }, port.ListenPort, port.Host, port.Port);

    /// <summary>Cambia el disquete de A: (null = expulsar). La apertura se hace aquí; el cambio, en el hilo de emulación.</summary>
    public void InsertFloppy(string? path)
    {
        var media = path is null ? null : DiskImage.Open(path, _config.WriteMode, _overlayDir);
        FloppyPath = path;
        _floppyMode = _config.WriteMode;
        Runner.Post(m => m.InsertFloppy(media));
    }

    /// <summary>Modo con que se abrió el disquete de A: (los de instalación no se modifican).</summary>
    DiskWriteMode _floppyMode;

    /// <summary>Nombre de la instantánea rápida (Ctrl+Alt+F5 / F9) de la versión activa.</summary>
    public static string QuickSnapshotName(string profile) => $"{profile} - rápida";

    /// <summary>Carpeta de las instantáneas.</summary>
    public static string SnapshotDirectory(string dataDir) => Path.Combine(dataDir, "snapshots");

    /// <summary>Carpeta donde se extraen los archivos comprimidos montados como unidad.</summary>
    public static string ArchiveCache(string dataDir) => Path.Combine(dataDir, "zips");

    /// <summary>
    /// Guarda una instantánea en el hilo de emulación (la máquina se detiene mientras tanto) y devuelve su ruta.
    /// </summary>
    public Task<string> SaveSnapshot(string dataDir, byte[]? thumbnail = null, string? fixedName = null)
    {
        string dir = SnapshotDirectory(dataDir);
        Directory.CreateDirectory(dir);
        string name = fixedName ?? $"{_config.ActiveProfile} {DateTime.Now:yyyy-MM-dd HH.mm.ss}";
        string path = Path.Combine(dir, string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)) + MachineSnapshot.Extension);
        var info = new SnapshotInfo
        {
            Description = Description,
            Profile = _config.ActiveProfile,
            HardDisk = HardDiskPath is { } hd ? new SnapshotDisk(Path.GetFullPath(hd), _config.WriteMode) : null,
            Floppy = FloppyPath is { } fd ? new SnapshotDisk(Path.GetFullPath(fd), _floppyMode) : null,
        };
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Runner.Post(m =>
        {
            string temp = path + ".tmp";
            try
            {
                using (var file = File.Create(temp)) MachineSnapshot.Save(m, info, file, thumbnail);
                File.Move(temp, path, overwrite: true);
                done.SetResult(path);
            }
            catch (Exception ex)
            {
                try { File.Delete(temp); } catch (IOException) { }
                done.SetException(ex);
            }
        });
        return done.Task;
    }

    /// <summary>
    /// Crea una sesión a partir de una instantánea. Los discos con overlay vuelven a como estaban al guardarla (el
    /// overlay anterior se copia antes a "*.overlay.antes-de-instantanea", por si acaso).
    /// </summary>
    public static EmulatorSession Restore(EmulatorConfig config, string dataDir, string snapshotPath)
    {
        string overlayDir = Path.Combine(dataDir, "overlays");
        IBlockDevice OpenDisk(SnapshotDisk disk)
        {
            if (disk.Mode == DiskWriteMode.Overlay)
            {
                string overlay = DiskImage.OverlayPathFor(disk.Path, overlayDir);
                if (File.Exists(overlay)) File.Copy(overlay, overlay + ".antes-de-instantanea", overwrite: true);
            }
            return DiskImage.Open(disk.Path, disk.Mode, overlayDir);
        }

        LoadedSnapshot loaded;
        using (var file = File.OpenRead(snapshotPath)) loaded = MachineSnapshot.Load(file, OpenDisk);
        var info = loaded.Info;
        string description = info.Description;
        return StartRestored(config, dataDir, loaded, description);
    }

    static EmulatorSession StartRestored(EmulatorConfig config, string dataDir, LoadedSnapshot loaded, string description)
    {
        var session = new EmulatorSession(config, dataDir, new MachineRunner(loaded.Machine), description, loaded.Warning)
        {
            FloppyPath = loaded.Floppy != null ? loaded.Info.Floppy?.Path : null,
            _floppyMode = loaded.Info.Floppy?.Mode ?? config.WriteMode,
            CdDrive = loaded.Drives.FirstOrDefault(d => d.IsCdRom),
            HardDiskPath = loaded.Info.HardDisk?.Path,
        };
        session.Runner.Start();
        return session;
    }

    public void CtrlAltDel() => Runner.Post(m => m.WarmReset());

    public void Dispose() => Runner.Dispose();

    /// <summary>
    /// Solo para pruebas (variable EMU_AUTOTYPE): teclea el texto en la máquina emulada a partir de los 8 s, una tecla
    /// cada 150 ms. <c>{2A 34 B4 AA}</c> envía scancodes en crudo (para teclas que dependen de la distribución).
    /// </summary>
    static void AutoType(PcMachine machine, string text)
    {
        var keys = new List<byte[]>();
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '{' && text.IndexOf('}', i) is var end and > 0)
            {
                keys.Add(text[(i + 1)..end].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(h => Convert.ToByte(h, 16)).ToArray());
                i = end;
            }
            else keys.Add(Emu.Machine.Input.UsKeyboard.ForChar(text[i]));
        }
        for (int k = 0; k < keys.Count; k++)
        {
            byte[] codes = keys[k];
            machine.Scheduler.ScheduleAtMs(8000 + k * 150, () => machine.Keyboard.EnqueueFromHost(codes));
        }
    }
}
