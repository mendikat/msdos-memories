using Emu.Storage;
using Emu.Storage.Fat;

namespace Emu.Tests;

public class StorageTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "emu-tests-" + Guid.NewGuid().ToString("N"));

    public StorageTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    string CreateImage(int sectors, byte fill = 0)
    {
        string path = Path.Combine(_dir, $"disk{Guid.NewGuid():N}.img");
        var data = new byte[sectors * 512];
        Array.Fill(data, fill);
        File.WriteAllBytes(path, data);
        return path;
    }

    [Theory]
    [InlineData(1_474_560, 80, 2, 18)]
    [InlineData(737_280, 80, 2, 9)]
    [InlineData(368_640, 40, 2, 9)]
    public void FloppyGeometry_FromSize(long size, int c, int h, int s)
    {
        Assert.Equal(new DiskGeometry(c, h, s), DiskGeometry.ForFloppy(size));
    }

    [Fact]
    public void ChsToLba_MatchesBiosConvention()
    {
        var g = new DiskGeometry(80, 2, 18);
        Assert.Equal(0, g.ToLba(0, 0, 1));
        Assert.Equal(18, g.ToLba(0, 1, 1));
        Assert.Equal(36, g.ToLba(1, 0, 1));
        Assert.Null(g.ToLba(0, 0, 0));   // los sectores empiezan en 1
        Assert.Null(g.ToLba(0, 0, 19));
        Assert.Null(g.ToLba(80, 0, 1));
    }

    [Fact]
    public void HardDiskGeometry_ComesFromPartitionTable()
    {
        string path = CreateImage(16 * 63 * 20);
        var mbr = new byte[512];
        mbr[0x1BE + 4] = 0x01;      // FAT12
        mbr[0x1BE + 5] = 15;        // cabeza final
        mbr[0x1BE + 6] = 63;        // sector final
        mbr[510] = 0x55;
        mbr[511] = 0xAA;
        using (var f = File.OpenWrite(path)) f.Write(mbr);

        using var disk = DiskImage.Open(path, DiskWriteMode.ReadOnly);
        Assert.Equal(new DiskGeometry(20, 16, 63), DiskGeometry.ForHardDisk(disk));
    }

    [Fact]
    public void Overlay_KeepsBaseIntact_AndPersistsChanges()
    {
        string image = CreateImage(100, fill: 0xAA);
        string overlayDir = Path.Combine(_dir, "overlays");
        var sector = new byte[512];
        Array.Fill(sector, (byte)0x55);

        using (var disk = DiskImage.Open(image, DiskWriteMode.Overlay, overlayDir))
        {
            disk.Write(10, sector);
            disk.Write(10, sector); // reescribir el mismo sector no crece el fichero
        }

        Assert.All(File.ReadAllBytes(image), b => Assert.Equal(0xAA, b));
        string overlay = DiskImage.OverlayPathFor(image, overlayDir);
        Assert.Equal(16 + 8 + 512, new FileInfo(overlay).Length);

        using var reopened = DiskImage.Open(image, DiskWriteMode.Overlay, overlayDir);
        var read = new byte[1024];
        reopened.Read(9, read);
        Assert.Equal(0xAA, read[0]);    // sector 9 de la base
        Assert.Equal(0x55, read[512]);  // sector 10 del overlay
    }

    [Fact]
    public void DiscardMode_ForgetsChanges()
    {
        string image = CreateImage(10);
        using (var disk = DiskImage.Open(image, DiskWriteMode.Discard))
        {
            disk.Write(0, [1, 2, 3, .. new byte[509]]);
            var back = new byte[512];
            disk.Read(0, back);
            Assert.Equal(1, back[0]);
        }
        Assert.Equal(0, File.ReadAllBytes(image)[0]);
    }

    [Fact]
    public void Overlay_RejectsDifferentBaseSize()
    {
        string image = CreateImage(10);
        string overlayDir = Path.Combine(_dir, "ov");
        using (var d = DiskImage.Open(image, DiskWriteMode.Overlay, overlayDir)) d.Write(0, new byte[512]);
        File.WriteAllBytes(image, new byte[20 * 512]);
        Assert.Throws<InvalidDataException>(() => DiskImage.Open(image, DiskWriteMode.Overlay, overlayDir));
    }

    [SkippableImageFact("hd622.img")]
    public void Fat_OverwritesFileInPlace_OnlyInOverlay()
    {
        string image = TestImages.Path("hd622.img");
        var originalLength = new FileInfo(image).LastWriteTimeUtc;
        using var disk = DiskImage.Open(image, DiskWriteMode.Discard);
        var volume = FatVolume.Open(disk)!;
        var content = System.Text.Encoding.ASCII.GetBytes("FILES=40\r\nLASTDRIVE=Z\r\n");

        Assert.True(volume.OverwriteFile(@"\CONFIG.SYS", content));
        Assert.Equal(content, FatVolume.Open(disk)!.ReadFile(@"\CONFIG.SYS"));
        Assert.False(volume.OverwriteFile(@"\NOEXISTE.SYS", content));
        var big = new byte[100_000];
        Random.Shared.NextBytes(big);
        Assert.True(volume.OverwriteFile(@"\CONFIG.SYS", big));                // no cabe en sus clústeres: se reasigna
        Assert.Equal(big, FatVolume.Open(disk)!.ReadFile(@"\CONFIG.SYS"));
        Assert.Equal(originalLength, new FileInfo(image).LastWriteTimeUtc);       // la imagen no se tocó
    }

    /// <summary>Disquete FAT12 de 1,44 MB vacío (BPB estándar), en memoria.</summary>
    IBlockDevice BlankFloppy()
    {
        string path = CreateImage(2880);
        var disk = DiskImage.Open(path, DiskWriteMode.Discard);
        var boot = new byte[512];
        boot[0] = 0xEB; boot[1] = 0x3C; boot[2] = 0x90;
        BitConverter.GetBytes((ushort)512).CopyTo(boot, 11);
        boot[13] = 1;                                           // sectores por clúster
        BitConverter.GetBytes((ushort)1).CopyTo(boot, 14);      // reservados
        boot[16] = 2;                                           // FAT
        BitConverter.GetBytes((ushort)224).CopyTo(boot, 17);    // entradas raíz
        BitConverter.GetBytes((ushort)2880).CopyTo(boot, 19);
        boot[21] = 0xF0;
        BitConverter.GetBytes((ushort)9).CopyTo(boot, 22);      // sectores por FAT
        boot[510] = 0x55; boot[511] = 0xAA;
        disk.Write(0, boot);
        var fat = new byte[512];
        fat[0] = 0xF0; fat[1] = 0xFF; fat[2] = 0xFF;
        disk.Write(1, fat);
        disk.Write(10, fat);
        return disk;
    }

    [Fact]
    public void Fat12_CreatesDirectoriesAndFiles()
    {
        using var disk = BlankFloppy();
        var volume = FatVolume.Open(disk)!;
        Assert.True(volume.IsFat12);
        long free = volume.FreeBytes;

        Assert.True(volume.CreateDirectory(@"\UNO\DOS"));
        var big = new byte[5000];
        Random.Shared.NextBytes(big);
        Assert.True(volume.WriteFile(@"\UNO\DOS\DATOS.BIN", big));
        Assert.True(volume.WriteFile(@"\LEEME.TXT", "hola"u8));
        // Muchas entradas: el subdirectorio (1 clúster = 16 entradas) tiene que crecer
        for (int i = 0; i < 40; i++) Assert.True(volume.WriteFile($@"\UNO\F{i}.TXT", System.Text.Encoding.ASCII.GetBytes($"fichero {i}")));
        Assert.False(volume.WriteFile(@"\NOEXISTE\A.TXT", "x"u8));
        Assert.False(volume.WriteFile(@"\NOMBRELARGO.TEXTO", "x"u8));

        var reopened = FatVolume.Open(disk)!;
        Assert.Equal(big, reopened.ReadFile(@"\UNO\DOS\DATOS.BIN"));
        Assert.Equal("hola"u8.ToArray(), reopened.ReadFile(@"\LEEME.TXT"));
        Assert.Equal("fichero 39", System.Text.Encoding.ASCII.GetString(reopened.ReadFile(@"\UNO\F39.TXT")!));
        Assert.Contains(reopened.ListDirectory(@"\UNO")!, e => e.Name == "DOS" && e.IsDirectory);

        // Sustituir un fichero por otro más pequeño libera clústeres
        Assert.True(reopened.WriteFile(@"\UNO\DOS\DATOS.BIN", "corto"u8));
        Assert.Equal("corto"u8.ToArray(), FatVolume.Open(disk)!.ReadFile(@"\UNO\DOS\DATOS.BIN"));
        Assert.True(FatVolume.Open(disk)!.FreeBytes < free);
        Assert.False(FatVolume.Open(disk)!.WriteFile(@"\ENORME.BIN", new byte[2 * 1024 * 1024])); // no cabe
    }

    [SkippableImageFact("hd622.img")]
    public void Fat_ReadsConfigSysFromRealImage()
    {
        using var disk = DiskImage.Open(TestImages.Path("hd622.img"), DiskWriteMode.ReadOnly);
        var volume = FatVolume.Open(disk)!;
        Assert.False(volume.IsFat12);
        var config = System.Text.Encoding.ASCII.GetString(volume.ReadFile(@"\CONFIG.SYS")!);
        Assert.Contains("HIMEM.SYS", config, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(volume.ListDirectory(@"\DOS")!, e => e.Name == "EGA.CPI");
    }
}
