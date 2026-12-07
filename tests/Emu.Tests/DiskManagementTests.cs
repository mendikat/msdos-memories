using Emu.Core.X86;
using Emu.Machine;
using Emu.Machine.Input;
using Emu.Machine.Video;
using Emu.Storage;

namespace Emu.Tests;

/// <summary>Fase 5: discos nuevos, overlays e instalación de MS-DOS desde disquetes.</summary>
public class DiskManagementTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "emu-disks-" + Guid.NewGuid().ToString("N"));

    public DiskManagementTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void BlankHardDisk_HasDosBoxGeometry_AndIsNotBootable()
    {
        string path = Path.Combine(_dir, "nuevo.img");
        var g = DiskMaintenance.CreateBlankHardDisk(path, 120);
        Assert.Equal(new DiskGeometry(243, 16, 63), g);
        Assert.Equal(g.TotalSectors * 512, new FileInfo(path).Length);
        Assert.Throws<IOException>(() => DiskMaintenance.CreateBlankHardDisk(path, 40)); // no se sobrescribe

        using var disk = DiskImage.Open(path, DiskWriteMode.ReadOnly);
        Assert.False(DiskMaintenance.HasBootablePartition(disk));
        Assert.Equal(g, DiskGeometry.ForHardDisk(disk)); // sin tabla de particiones: 16 cabezas, 63 sectores
    }

    [Theory]
    [InlineData(500, 16)]
    [InlineData(1000, 32)]
    [InlineData(2000, 64)]
    [InlineData(4000, 128)]
    public void BigBlankHardDisk_UsesLbaAssistedTranslation(int sizeMb, int heads)
    {
        string path = Path.Combine(_dir, $"d{sizeMb}.img");
        var g = DiskMaintenance.CreateBlankHardDisk(path, sizeMb);
        Assert.Equal(heads, g.Heads);
        Assert.Equal(63, g.SectorsPerTrack);
        Assert.InRange(g.Cylinders, 900, 1024);
        using var disk = DiskImage.Open(path, DiskWriteMode.ReadOnly);
        Assert.Equal(g, DiskGeometry.ForHardDisk(disk));
    }

    /// <summary>INT 13h: geometría traducida (AH=08h) y extensiones LBA (AH=41h/42h/43h/48h) más allá de 504 MB.</summary>
    [Fact]
    public void Int13Extensions_ReadAndWriteBeyondChsLimit()
    {
        string path = Path.Combine(_dir, "grande.img");
        DiskMaintenance.CreateBlankHardDisk(path, 1000);
        using var disk = DiskImage.Open(path, DiskWriteMode.Discard);
        using var m = new Emu.Machine.PcMachine(new Emu.Machine.MachineOptions
        {
            Cpu = Emu.Core.X86.CpuModel.I80386, CyclesPerMs = 5_000, HardDisk = disk, Fonts = Emu.Machine.Video.FontSet.Blank(),
        });
        m.Run(m.Scheduler.MsToTicks(300));

        const uint lba = 2_000_000; // ~977 MB: inalcanzable con CHS de 16 cabezas
        void Dap(uint at, ushort buffer)
        {
            m.Memory.Write16(at, 0x0010);
            m.Memory.Write16(at + 2, 1);
            m.Memory.Write16(at + 4, buffer);
            m.Memory.Write16(at + 6, 0);
            m.Memory.Write32(at + 8, lba);
            m.Memory.Write32(at + 12, 0);
        }
        Dap(0x600, 0x0800);
        Dap(0x620, 0x1000);
        m.Memory.Write16(0x640, 0x1A);
        for (uint i = 0; i < 512; i++) m.Memory.Write8(0x800 + i, (byte)(i * 7 + 3));

        TestPrograms.Load(m,
            0xB4, 0x08, 0xB2, 0x80, 0xCD, 0x13, 0x88, 0x36, 0x00, 0x05,                    // AH=08h → [500h] = DH
            0xB4, 0x41, 0xBB, 0xAA, 0x55, 0xB2, 0x80, 0xCD, 0x13, 0x89, 0x1E, 0x02, 0x05,  // AH=41h → [502h] = BX
            0xB4, 0x43, 0xB0, 0x00, 0xB2, 0x80, 0xBE, 0x00, 0x06, 0xCD, 0x13,              // AH=43h: escribe
            0xB4, 0x42, 0xB2, 0x80, 0xBE, 0x20, 0x06, 0xCD, 0x13,                          // AH=42h: lee en 1000h
            0xB4, 0x48, 0xB2, 0x80, 0xBE, 0x40, 0x06, 0xCD, 0x13);                         // AH=48h: parámetros
        Assert.True(TestPrograms.RunUntilFinished(m));

        Assert.Equal(31, m.Memory.Read8(0x500));            // 32 cabezas
        Assert.Equal(0xAA55, m.Memory.Read16(0x502));       // extensiones presentes
        for (uint i = 0; i < 512; i++) Assert.Equal((byte)(i * 7 + 3), m.Memory.Read8(0x1000 + i));
        Assert.Equal(1, m.Memory.Read16(0x622));             // sectores leídos
        Assert.Equal((uint)(disk.SectorCount), m.Memory.Read32(0x640 + 16));
    }

    [Fact]
    public void Overlay_CanBeCommittedOrDiscarded()
    {
        string image = Path.Combine(_dir, "disco.img");
        File.WriteAllBytes(image, new byte[100 * 512]);
        string overlayDir = Path.Combine(_dir, "ov");
        string overlay = DiskImage.OverlayPathFor(image, overlayDir);

        using (var disk = DiskImage.Open(image, DiskWriteMode.Overlay, overlayDir))
        {
            disk.Write(3, Enumerable.Repeat((byte)0x33, 512).ToArray());
            disk.Write(7, Enumerable.Repeat((byte)0x77, 512).ToArray());
        }
        Assert.Equal(2, DiskMaintenance.OverlaySectors(overlay));

        Assert.Equal(2, DiskMaintenance.CommitOverlay(image, overlay));
        Assert.False(File.Exists(overlay));
        var bytes = File.ReadAllBytes(image);
        Assert.Equal(0x33, bytes[3 * 512]);
        Assert.Equal(0x77, bytes[7 * 512 + 511]);
        Assert.Equal(0, bytes[4 * 512]);

        using (var disk = DiskImage.Open(image, DiskWriteMode.Overlay, overlayDir))
            disk.Write(0, Enumerable.Repeat((byte)0xEE, 512).ToArray());
        DiskMaintenance.DiscardOverlay(overlay);
        using (var disk = DiskImage.Open(image, DiskWriteMode.Overlay, overlayDir))
        {
            var sector = new byte[512];
            disk.Read(0, sector);
            Assert.Equal(0, sector[0]); // se volvió a la imagen guardada
        }
    }

    [SkippableImageFact("hd622.img")]
    public void InstalledImage_IsBootable()
    {
        using var disk = DiskImage.Open(TestImages.Path("hd622.img"), DiskWriteMode.ReadOnly);
        Assert.True(DiskMaintenance.HasBootablePartition(disk));
    }

    /// <summary>
    /// Instalación completa de MS-DOS 6.22 desde los disquetes originales en un disco nuevo:
    /// FDISK, reinicio, FORMAT, copia con cambios de disco y arranque final desde C:.
    /// </summary>
    [SkippableImageFact(@"msdos622\disk1.img")]
    public void InstallsMsDos622FromFloppies()
    {
        string hdPath = Path.Combine(_dir, "instalacion.img");
        DiskMaintenance.CreateBlankHardDisk(hdPath, 80);
        using var hd = DiskImage.Open(hdPath, DiskWriteMode.WriteThrough);
        string Floppy(int n) => TestImages.Path($@"msdos622\disk{n}.img");

        using var m = new PcMachine(new MachineOptions
        {
            Cpu = CpuModel.I80386,
            CyclesPerMs = 20_000,
            HardDisk = hd,
            FloppyA = DiskImage.Open(Floppy(1), DiskWriteMode.Discard),
        });

        void Step(string waitFor, double maxSeconds = 120)
        {
            for (int s = 0; s < maxSeconds; s++)
            {
                m.Run(m.Scheduler.MsToTicks(1000));
                if (Screen(m).Contains(waitFor, StringComparison.OrdinalIgnoreCase)) return;
            }
            Assert.Fail($"No apareció «{waitFor}»:\n{Screen(m)}");
        }
        void Enter() { m.Keyboard.EnqueueFromHost(0x1C, 0x9C); m.Run(m.Scheduler.MsToTicks(500)); }

        Step("Welcome to Setup", 30); Enter();
        Step("Configure unallocated disk space"); Enter();
        Step("Setup will restart your computer"); Enter();
        Step("The settings are correct"); Enter();
        Step(@"C:\DOS"); Enter();
        Step("Setup Disk #2"); m.InsertFloppy(DiskImage.Open(Floppy(2), DiskWriteMode.Discard)); Enter();
        Step("Setup Disk #3"); m.InsertFloppy(DiskImage.Open(Floppy(3), DiskWriteMode.Discard)); Enter();
        Step("Remove disks"); m.InsertFloppy(null); Enter();
        Step("MS-DOS Setup Complete"); Enter();
        Step(@"C:\>", 60);

        m.Keyboard.EnqueueFromHost(UsKeyboard.ForText("ver\n"));
        Step("MS-DOS Version 6.22", 10);
        Assert.True(DiskMaintenance.HasBootablePartition(hd));
    }

    static string Screen(PcMachine m) => string.Join("\n", ScreenRenderer.GetTextLines(m));
}
