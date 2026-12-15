using Emu.Core.Bus;
using Emu.Core.Timing;
using Emu.Core.X86;
using Emu.Hardware;
using Emu.Hardware.Audio;
using Emu.HostFs;
using Emu.Machine.Input;
using Emu.Machine.Bios;
using Emu.Hardware.Serial;
using Emu.Machine.Dos;
using Emu.Machine.Network;
using Emu.Machine.Printing;
using Emu.Machine.Serial;
using Emu.Machine.Video;
using Emu.Storage;

namespace Emu.Machine;

public sealed class MachineOptions
{
    public CpuModel Cpu { get; init; } = CpuModel.I8086;

    /// <summary>Instrucciones por milisegundo emulado.</summary>
    public double CyclesPerMs { get; init; } = 20_000;

    /// <summary>Memoria total en MB (8086/186: siempre 1 MB; 286: hasta 16 MB).</summary>
    public int MemoryMB { get; init; } = 16;

    public IBlockDevice? HardDisk { get; init; }

    /// <summary>Disquete insertado en A: al encender. Si es arrancable, la máquina arranca desde él (como un PC real).</summary>
    public IBlockDevice? FloppyA { get; init; }

    public FontSet Fonts { get; init; } = FontSet.Blank();

    /// <summary>Carpetas del anfitrión que DOS verá como unidades de red (P:, R:...).</summary>
    public IReadOnlyList<HostDrive> HostDrives { get; init; } = [];

    /// <summary>Sound Blaster (modelo <see cref="BlasterModel"/>) en <see cref="BlasterPort"/>. El altavoz está siempre.</summary>
    public bool SoundBlaster { get; init; } = true;
    public int BlasterPort { get; init; } = Hardware.Audio.SoundBlaster.DefaultBase;
    /// <summary>IRQ de la Sound Blaster; la 2 se entrega como IRQ 9, como en un AT.</summary>
    public int BlasterIrq { get; init; } = Hardware.Audio.SoundBlaster.DefaultIrq;
    public int BlasterDma { get; init; } = Hardware.Audio.SoundBlaster.DefaultDma;
    public Emu.Core.SoundBlasterModel BlasterModel { get; init; } = Emu.Core.SoundBlasterModel.Sb2;
    /// <summary>DMA de 16 bits (5-7) de la Sound Blaster 16.</summary>
    public int BlasterHighDma { get; init; } = Hardware.Audio.SoundBlaster.DefaultHighDma;

    /// <summary>Chip FM OPL2 (AdLib) en 388h.</summary>
    public bool Adlib { get; init; } = true;

    /// <summary>MPU-401 en 330h (modo UART).</summary>
    public bool Mpu401 { get; init; } = true;

    /// <summary>Gravis Ultrasound en <see cref="GusPort"/> (puede convivir con la Sound Blaster si no comparten recursos).</summary>
    public bool Gus { get; init; }
    public int GusPort { get; init; } = GravisUltrasound.DefaultBase;
    public int GusIrq { get; init; } = GravisUltrasound.DefaultIrq;
    public int GusDma { get; init; } = GravisUltrasound.DefaultDma;

    /// <summary>Tarjeta de vídeo que declara la BIOS.</summary>
    public Emu.Core.VideoAdapter Video { get; init; } = Emu.Core.VideoAdapter.Svga;

    /// <summary>Puerto de juegos en 201h (joysticks).</summary>
    public bool GamePort { get; init; } = true;

    /// <summary>COM1 (3F8h, IRQ 4) y COM2 (2F8h, IRQ 3), y lo que llevan conectado.</summary>
    public SerialOptions Com1 { get; init; } = new(SerialKind.Empty);
    public SerialOptions Com2 { get; init; } = new(SerialKind.Absent);

    /// <summary>Lo conectado a LPT1 (378h); null: no hay puerto paralelo.</summary>
    public ParallelDevice? Lpt1 { get; init; } = ParallelDevice.Printer;

    /// <summary>Carpeta y formato de lo que se imprime por LPT1.</summary>
    public string PrintFolder { get; init; } = Path.Combine(Path.GetTempPath(), "MsDosMemories", "impresiones");
    public PrintFormat PrintFormat { get; init; } = PrintFormat.Pdf;

    /// <summary>Red IPX por UDP (null: no hay).</summary>
    public IpxOptions? Ipx { get; init; }
}

/// <summary>Qué hay en un puerto serie.</summary>
public enum SerialKind
{
    /// <summary>El puerto no existe.</summary>
    Absent,
    /// <summary>El puerto existe, sin nada conectado.</summary>
    Empty,
    /// <summary>Ratón serie de Microsoft.</summary>
    Mouse,
    /// <summary>Módem Hayes por TCP (ATDT servidor:puerto); escucha llamadas en <see cref="SerialOptions.ListenPort"/>.</summary>
    Modem,
    /// <summary>Cable null-modem por TCP: escucha en <see cref="SerialOptions.ListenPort"/> o se conecta a Host:Port.</summary>
    NullModem,
}

public sealed record SerialOptions(SerialKind Kind, int? ListenPort = null, string? Host = null, int Port = 0);

/// <summary>Unidad de disco vista por el BIOS (INT 13h).</summary>
public sealed class DiskDrive(byte number)
{
    public byte Number { get; } = number;
    public bool IsFloppy => Number < 0x80;
    public IBlockDevice? Media { get; private set; }
    public DiskGeometry Geometry { get; private set; }

    /// <summary>Línea de "disco cambiado" de las disqueteras.</summary>
    public bool Changed { get; set; }

    public void Insert(IBlockDevice? media)
    {
        Media?.Dispose();
        Media = media;
        Changed = true;
        Geometry = media is null
            ? default
            : IsFloppy
                ? DiskGeometry.ForFloppy(media.SectorCount * IBlockDevice.SectorSize) ?? new DiskGeometry(80, 2, 18)
                : DiskGeometry.ForHardDisk(media);
    }
}

/// <summary>
/// PC compatible: CPU, memoria, PIC, PIT, teclado, CMOS, VGA (texto) y BIOS emulado.
/// Todos los métodos se llaman desde el hilo de emulación (ver <see cref="MachineRunner"/>).
/// </summary>
public sealed class PcMachine : IDisposable
{
    public const int ConventionalMemoryKb = 640;

    /// <summary>Duración de un acceso a un puerto de E/S (bus ISA a ~8 MHz).</summary>
    public const double IoDelayMs = 0.001;

    public PcMachine(MachineOptions options)
    {
        Options = options;
        Scheduler = new Scheduler(options.CyclesPerMs);

        // 8086/186: bus de 20 bits y 1 MB. 286: 24 bits. 386: 32 bits. A20 desactivada al arrancar (AT).
        int addressBits = options.Cpu switch { <= CpuModel.I80186 => 20, CpuModel.I80286 => 24, _ => 32 };
        int memoryMb = options.Cpu <= CpuModel.I80186 ? 1 : Math.Clamp(options.MemoryMB, 1, options.Cpu == CpuModel.I80286 ? 16 : 64);
        Memory = new MemoryBus(memoryMb * 1024 * 1024, addressBits);
        if (addressBits > 20) Memory.A20Enabled = false;
        // C8000-EFFFF: sin ROM ni RAM, como en un PC real (EMM386 usa esa zona para la memoria superior)
        Memory.Map(0xC8000, 0x28000, OpenBus.Instance);
        ExtendedMemoryKb = Math.Min(memoryMb * 1024 - 1024, 0xFFFF);
        Io = new IoBus();
        // Cada acceso a un puerto cuesta ~1 µs como en el bus ISA (los bucles de espera de los programas cuentan con ello)
        long ioDelay = Math.Max(1, Scheduler.MsToTicks(IoDelayMs));
        Io.AccessDelay = () => Scheduler.Now += ioDelay;

        Pic = new DualPic();
        Pic.RegisterPorts(Io);
        Pit = new Pit8254(Scheduler, () => Pic.RaiseIrq(0));
        Pit.RegisterPorts(Io);
        Keyboard = new Keyboard8042(Scheduler, () => Pic.RaiseIrq(1))
        {
            ResetRequested = () => _resetPending = true,
            A20Changed = on => Memory.A20Enabled = on,
            AuxIrq = () => Pic.RaiseIrq(12),
        };
        Keyboard.RegisterPorts(Io);
        if (addressBits > 20)
        {
            new SystemControlPortA(on => Memory.A20Enabled = on, () => Memory.A20Enabled, () => _resetPending = true)
                .RegisterPorts(Io);
        }
        Cmos = new CmosRtc(ConventionalMemoryKb, ExtendedMemoryKb, floppyTypes: 0x40, hardDiskType: 0x00);
        Cmos.RegisterPorts(Io);
        Vga = new VgaDevice(() => Scheduler.NowMs);
        if (ClassicVideo.IsClassic(options.Video))
        {
            // CGA, Tandy y Hercules: no hay puertos ni memoria de VGA ni ROM de vídeo; B0000h-BFFFFh es RAM
            Classic = new ClassicVideo(options.Video, Vga, Memory, () => Scheduler.NowMs);
            Classic.RegisterPorts(Io);
            Classic.Map(Memory);
            Memory.Map(0xC0000, 0x8000, OpenBus.Instance);
        }
        else
        {
            Vga.RegisterPorts(Io);
            Memory.Map(0xA0000, 0x10000, Vga); // memoria planar
            // B0000h-BFFFFh (texto y CGA) solo responde donde lo pone el mapa de memoria (GC6)
            Memory.Map(0xB0000, 0x10000, new VgaTextWindow(Vga, Memory.Ram));
        }
        if (options.Video == Emu.Core.VideoAdapter.S3Trio64 && addressBits == 32)
        {
            S3 = new S3Trio64(Vga, Memory);
            S3.RegisterPorts(Io);
        }

        // Sonido: el mezclador genera muestras hasta "ahora" antes de cada cambio y cada pocos milisegundos
        Mixer = new AudioMixer(() => Scheduler.NowMs);
        Pit.BeforeSpeakerChange = Mixer.Sync;
        Mixer.Add(Pit);
        Dma = new Dma8237(Memory);
        Dma.RegisterPorts(Io);
        if (options.Video == Emu.Core.VideoAdapter.Tandy)
        {
            // Después del DMA: ocupa parte de los puertos del segundo controlador, que la Tandy no tiene
            TandySound = new Sn76489(Mixer.Sync);
            TandySound.RegisterPorts(Io);
            Mixer.Add(TandySound);
        }
        // El chip FM es un OPL3 en la Sound Blaster Pro 2 y la 16, y un OPL2 en la AdLib y la Sound Blaster 2.0
        bool opl3 = options.SoundBlaster && options.BlasterModel != Emu.Core.SoundBlasterModel.Sb2;
        Opl = new Opl3(() => Scheduler.NowMs, Mixer.Sync, opl3);
        if (options.Adlib)
        {
            Opl.RegisterPorts(Io);
            Mixer.Add(Opl);
        }
        if (options.SoundBlaster)
        {
            // En un AT la línea IRQ 2 del bus llega al PIC como IRQ 9 (la 2 es la cascada del esclavo)
            int irq = options.BlasterIrq == 2 ? 9 : options.BlasterIrq;
            SoundBlaster = new SoundBlaster(Scheduler, Dma, options.Adlib ? Opl : null,
                () => Pic.RaiseIrq(irq), () => Pic.LowerIrq(irq), Mixer.Sync, (ushort)options.BlasterPort, options.BlasterDma,
                options.BlasterModel, options.BlasterHighDma, options.BlasterIrq);
            SoundBlaster.RegisterPorts(Io);
            Mixer.Add(SoundBlaster);
        }
        if (options.Gus)
        {
            int irq = options.GusIrq == 2 ? 9 : options.GusIrq;
            Gus = new GravisUltrasound(Scheduler, Dma, () => Pic.RaiseIrq(irq), () => Pic.LowerIrq(irq), Mixer.Sync,
                (ushort)options.GusPort, options.GusDma);
            Gus.RegisterPorts(Io);
            Mixer.Add(Gus);
        }
        CdAudio = new CdAudioPlayer(this);
        Mixer.Add(CdAudio);
        Mpu401 = new Mpu401 { BeforeOutput = Mixer.Sync };
        if (options.Mpu401) Mpu401.RegisterPorts(Io);

        // Puertos: juegos, serie y paralelo
        if (options.GamePort)
        {
            GamePort = new GamePort(() => Scheduler.NowMs);
            GamePort.RegisterPorts(Io);
        }
        SerialPorts = [CreateSerial(options.Com1, 0x3F8, 4), CreateSerial(options.Com2, 0x2F8, 3)];
        if (options.Lpt1 is { } lpt)
        {
            Parallel = new ParallelPort(ParallelPort.Lpt1, lpt, Mixer.Sync);
            Parallel.RegisterPorts(Io);
            if (Parallel.IsSound) Mixer.Add(Parallel);
            else Parallel.Printer = Printer = new PrinterSpool(Scheduler, options.PrintFolder, options.PrintFormat);
        }
        ScheduleAudioSync();

        FloppyA = new DiskDrive(0x00);
        HardDisk = new DiskDrive(0x80);
        FloppyA.Insert(options.FloppyA);
        HardDisk.Insert(options.HardDisk);

        Cpu = new Cpu(options.Cpu, Memory, Io) { InterruptSource = Pic };
        Redirector = new NetworkRedirector(this, options.HostDrives); // siempre: las unidades se pueden montar en caliente
        if (options.Ipx != null) Ipx = new IpxLink(options.Ipx);
        Bios = new PcBios(this, options.Fonts);
        Cpu.CallbackHandler = Bios.Dispatch;
        Bios.Install();
        Bios.StartMousePolling();
        if (Ipx != null) Bios.StartIpxPolling();

        Keyboard.Start();
        Cpu.Reset();
    }

    public MachineOptions Options { get; }
    public Scheduler Scheduler { get; }
    public MemoryBus Memory { get; }
    public IoBus Io { get; }
    public Cpu Cpu { get; }
    public DualPic Pic { get; }
    public Pit8254 Pit { get; }
    public Keyboard8042 Keyboard { get; }
    public CmosRtc Cmos { get; }
    public VgaDevice Vga { get; }

    /// <summary>Registros de la CGA, la Tandy o la Hercules (null con las demás tarjetas).</summary>
    public ClassicVideo? Classic { get; }

    /// <summary>La pantalla está en un modo gráfico (no de texto).</summary>
    public bool IsGraphicsMode => Classic?.IsGraphics ?? (Vga.Graphics[6] & 1) != 0;

    /// <summary>Sonido de tres voces de la Tandy (solo con esa tarjeta de vídeo).</summary>
    public Sn76489? TandySound { get; }

    /// <summary>Extensiones S3 Trio64 de la VGA (solo con esa tarjeta y una CPU 386 o superior).</summary>
    public S3Trio64? S3 { get; }
    public AudioMixer Mixer { get; }
    public Dma8237 Dma { get; }
    public Opl3 Opl { get; }
    public SoundBlaster? SoundBlaster { get; }
    public GravisUltrasound? Gus { get; }

    /// <summary>Música de las pistas de audio del CD-ROM.</summary>
    public CdAudioPlayer CdAudio { get; }

    /// <summary>Interfaz MIDI MPU-401 en 330h (modo UART); la música sale por <see cref="Mpu401.Output"/>.</summary>
    public Mpu401 Mpu401 { get; }
    public PcBios Bios { get; }

    /// <summary>Puerto de juegos (null si está desactivado).</summary>
    public GamePort? GamePort { get; }

    /// <summary>COM1 y COM2 (null el que no existe).</summary>
    public Uart16550?[] SerialPorts { get; } = [];

    /// <summary>LPT1 (null si no hay).</summary>
    public ParallelPort? Parallel { get; }

    /// <summary>Cola de la impresora de LPT1 (null si no hay impresora).</summary>
    public PrinterSpool? Printer { get; }

    /// <summary>Tarjeta de red IPX (null si no hay).</summary>
    public IpxLink? Ipx { get; }

    Uart16550? CreateSerial(SerialOptions options, ushort port, int irq)
    {
        if (options.Kind == SerialKind.Absent) return null;
        var uart = new Uart16550(port, irq, Scheduler, () => Pic.RaiseIrq(irq), () => Pic.LowerIrq(irq));
        uart.RegisterPorts(Io);
        uart.Peer = options.Kind switch
        {
            SerialKind.Mouse => new SerialMouse(HostMouse),
            SerialKind.Modem => new HayesModem(options.ListenPort),
            SerialKind.NullModem => new NullModemLink(options.ListenPort, options.Host, options.Port),
            _ => null,
        };
        return uart;
    }

    /// <summary>Ratón del anfitrión (lo alimenta la interfaz; lo lee el controlador INT 33h).</summary>
    public HostMouse HostMouse { get; } = new();

    /// <summary>Cursor del ratón para el renderizador.</summary>
    public MouseState Mouse => Bios.Mouse;

    void ScheduleAudioSync() => Scheduler.Schedule(Scheduler.MsToTicks(2), () =>
    {
        Mixer.Sync();
        ScheduleAudioSync();
    });
    public DiskDrive FloppyA { get; }
    public DiskDrive HardDisk { get; }

    /// <summary>Redirector de las unidades del anfitrión (existe aunque no haya ninguna montada todavía).</summary>
    public NetworkRedirector? Redirector { get; }

    /// <summary>Memoria por encima de 1 MB, en KB (la que informa INT 15h AH=88h).</summary>
    public int ExtendedMemoryKb { get; }

    bool _resetPending;

    /// <summary>Ejecuta <paramref name="ticks"/> ticks de tiempo emulado (instrucciones, o espera en HLT).</summary>
    public void Run(long ticks)
    {
        var scheduler = Scheduler;
        var cpu = Cpu;
        long end = scheduler.Now + ticks;

        while (scheduler.Now < end)
        {
            long target = Math.Min(end, scheduler.NextEventTime);
            cpu.Run(ref scheduler.Now, target);
            // Si la CPU para antes (HLT sin interrupciones que atender, o apagado) se salta hasta el siguiente evento
            if (scheduler.Now < target) scheduler.Now = target;
            scheduler.RunDue();

            if (_resetPending || cpu.ShutdownPending)
            {
                // Reinicio por el 8042, el puerto 92h o un triple fallo: el POST mira el código de apagado de la CMOS
                _resetPending = false;
                ResetCpuKeepingMemory();
            }
        }
    }

    /// <summary>
    /// Avanza <paramref name="ticks"/> ticks de tiempo emulado sin ejecutar instrucciones (temporizadores, sonido y DMA
    /// siguen su curso). Lo usa el ejecutor cuando el anfitrión no da abasto: la CPU emulada pierde velocidad, pero el
    /// tiempo sigue al reloj real.
    /// </summary>
    public void Idle(long ticks)
    {
        var scheduler = Scheduler;
        long end = scheduler.Now + ticks;
        while (scheduler.Now < end)
        {
            scheduler.Now = Math.Min(end, scheduler.NextEventTime);
            scheduler.RunDue();
        }
    }

    /// <summary>Ctrl+Alt+Supr: reinicio en caliente (sin test de memoria).</summary>
    public void WarmReset()
    {
        Memory.Write16(0x472, 0x1234);
        Cmos.Write(0x0F, 0);
        ResetCpuKeepingMemory();
    }

    /// <summary>Reinicio en frío: borra la memoria y vuelve a ejecutar el POST.</summary>
    public void ColdReset()
    {
        Array.Clear(Memory.Ram);
        Cmos.Write(0x0F, 0);
        Bios.Install();
        ResetCpuKeepingMemory();
    }

    void ResetCpuKeepingMemory()
    {
        Cpu.Reset();
        if (Memory.BusMask > 0xFFFFF) Memory.A20Enabled = false;
        Keyboard.ResetA20();
    }

    public void InsertFloppy(IBlockDevice? media) => FloppyA.Insert(media);

    public void Dispose()
    {
        foreach (var uart in SerialPorts) (uart?.Peer as IDisposable)?.Dispose();
        Ipx?.Dispose();
        Printer?.Flush(); // lo que quedara por imprimir no se pierde al apagar
        Redirector?.Reset();
        foreach (var cd in Redirector?.CdRomDrives ?? []) cd.SetImage(null); // cierra la ISO
        FloppyA.Insert(null);
        HardDisk.Insert(null);
    }
}
