using System.Text;
using Emu.Machine.Dos;
using Emu.Storage;
using Emu.Storage.Fat;

namespace Emu.Tests;

/// <summary>Copia de una carpeta de Windows 3.x a C:\WINDOWS y ajuste de CONFIG.SYS y AUTOEXEC.BAT.</summary>
public class WindowsInstallerTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "emu-win-" + Guid.NewGuid().ToString("N"));

    public WindowsInstallerTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "SYSTEM", "WIN32S"));
        File.WriteAllText(Path.Combine(_dir, "WIN.COM"), "win");
        File.WriteAllText(Path.Combine(_dir, "SYSTEM.INI"), "[386Enh]\r\ndevice=C:\\WINDOWS\\SYSTEM\\WIN32S\\W32S.386\r\n");
        File.WriteAllText(Path.Combine(_dir, "HIMEM.SYS"), "himem");
        File.WriteAllBytes(Path.Combine(_dir, "SYSTEM", "WIN32S", "W32S.386"), new byte[70_000]);
        File.WriteAllText(Path.Combine(_dir, "Nombre largo.txt"), "x");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [SkippableImageFact("hd622.img")]
    public void Install_CopiesTheTreeAndPreparesDos()
    {
        using var hd = DiskImage.Open(TestImages.Path("hd622.img"), DiskWriteMode.Discard);
        var volume = FatVolume.Open(hd)!;
        Assert.True(volume.OverwriteFile(@"\CONFIG.SYS", "FILES=30\r\n"u8));
        Assert.True(volume.OverwriteFile(@"\AUTOEXEC.BAT", "@ECHO OFF\r\nPATH C:\\DOS\r\n"u8));

        Assert.True(WindowsInstaller.LooksLikeWindows(_dir));
        var result = WindowsInstaller.Install(hd, _dir);

        Assert.Equal(4, result.Copied);
        Assert.Equal(["Nombre largo.txt"], result.Skipped);
        volume = FatVolume.Open(hd)!;
        Assert.Equal(70_000, volume.ReadFile(@"\WINDOWS\SYSTEM\WIN32S\W32S.386")!.Length);
        Assert.NotNull(volume.ListDirectory(@"\WINDOWS\TEMP"));
        string config = Encoding.Latin1.GetString(volume.ReadFile(@"\CONFIG.SYS")!);
        string autoexec = Encoding.Latin1.GetString(volume.ReadFile(@"\AUTOEXEC.BAT")!);
        Assert.StartsWith(@"DEVICE=C:\WINDOWS\HIMEM.SYS", config);
        Assert.Contains(@"PATH C:\DOS;C:\WINDOWS", autoexec);
        Assert.Contains(@"SET TEMP=C:\WINDOWS\TEMP", autoexec);

        // Segunda vez: nada que copiar ni que cambiar
        var again = WindowsInstaller.Install(hd, _dir);
        Assert.Equal(0, again.Copied);
        Assert.Empty(again.Changes);
    }

    /// <summary>
    /// El contenido de todos los disquetes de instalación acaba junto en C:\WININST (se prueba con los de MS-DOS 6.22,
    /// que también traen SETUP.EXE: los de Windows no se pueden incluir en las pruebas).
    /// </summary>
    [SkippableImageFact(@"msdos622\disk1.img")]
    public void StageSetup_CopiesEveryFloppyToOneFolder()
    {
        using var hd = DiskImage.Open(TestImages.Path("hd622.img"), DiskWriteMode.Discard);
        Assert.True(FatVolume.Open(hd)!.OverwriteFile(@"\CONFIG.SYS", "FILES=30\r\n"u8));
        string[] floppies = [.. Enumerable.Range(1, 3).Select(n => TestImages.Path($@"msdos622\disk{n}.img"))];

        var stage = WindowsInstaller.StageSetup(hd, InstallSourceReader.Read(floppies));

        var volume = FatVolume.Open(hd)!;
        var staged = volume.ListDirectory(WindowsInstaller.SetupDirectory)!.Where(e => !e.IsDirectory).Select(e => e.Name).ToList();
        Assert.Equal(stage.Files, staged.Count);
        Assert.Equal(@"C:\WININST\SETUP", stage.Command);
        Assert.Contains("SETUP.EXE", staged);
        foreach (string floppy in floppies) // de cada disquete hay al menos un fichero
        {
            using var fd = DiskImage.Open(floppy, DiskWriteMode.ReadOnly);
            Assert.Contains(FatVolume.Open(fd)!.ListDirectory(@"\")!.First(e => !e.IsDirectory && (e.Attributes & 0x08) == 0).Name, staged);
        }
        Assert.Equal(@"CONFIG.SYS: DEVICE=C:\DOS\HIMEM.SYS", stage.ConfigChange);
        Assert.Equal(0, WindowsInstaller.StageSetup(hd, InstallSourceReader.Read(floppies)).Files); // ya estaba todo
    }

    /// <summary>Como el .7z de Windows 3.11 en español de WinWorld: los ficheros de los discos sueltos e INSTALAR.EXE.</summary>
    [SkippableImageFact("hd622.img")]
    public void StageSetup_AcceptsAnArchiveWithLooseFiles()
    {
        string zip = Path.Combine(_dir, "Windows 3.11 [Spanish].zip");
        using (var archive = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create))
        {
            foreach (string name in new[] { "DISK1", "INSTALAR.EXE", "SETUP.INF", "sub/WIN386.EXE", "Léeme primero.txt" })
                using (var w = new StreamWriter(archive.CreateEntry(name).Open())) w.Write(name);
        }
        var files = InstallSourceReader.Read([zip]);
        Assert.Equal(["DISK1", "INSTALAR.EXE", "LÉEME PRIMERO.TXT", "SETUP.INF", "WIN386.EXE"], files.Keys.Order());

        using var hd = DiskImage.Open(TestImages.Path("hd622.img"), DiskWriteMode.Discard);
        var stage = WindowsInstaller.StageSetup(hd, files);
        Assert.Equal(@"C:\WININST\INSTALAR", stage.Command);
        Assert.Equal(4, stage.Files); // el nombre largo se omite
        Assert.NotNull(FatVolume.Open(hd)!.ReadFile(@"\WININST\WIN386.EXE"));
    }

    [SkippableImageFact(@"msdos622\disk2.img")]
    public void StageSetup_RejectsFloppiesWithoutSetup()
    {
        using var hd = DiskImage.Open(TestImages.Path("hd622.img"), DiskWriteMode.Discard);
        var ex = Assert.Throws<InvalidOperationException>(() => WindowsInstaller.StageSetup(hd, InstallSourceReader.Read([TestImages.Path(@"msdos622\disk2.img")])));
        Assert.Contains("INSTALAR.EXE", ex.Message);
    }
}
