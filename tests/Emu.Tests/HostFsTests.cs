using Emu.HostFs;
using Emu.Machine.Dos;
using Emu.Storage;
using Emu.Storage.Fat;

namespace Emu.Tests;

public class HostFsTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "emu-hostfs-" + Guid.NewGuid().ToString("N"));

    public HostFsTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData("FILE.TXT", true)]
    [InlineData("README", true)]
    [InlineData("ESPAÑA.TXT", true)]
    [InlineData("TOOLONGNAME.TXT", false)]
    [InlineData("A.HTML", false)]
    [InlineData("TWO.DOTS.TXT", false)]
    [InlineData("WITH SPACE.TXT", false)]
    public void Valid83(string name, bool expected) => Assert.Equal(expected, DosNames.IsValid83(name));

    [Fact]
    public void FcbConversionAndWildcards()
    {
        Assert.Equal("FILE    TXT", DosNames.ToFcb("FILE.TXT"));
        Assert.Equal("FILE.TXT", DosNames.FromFcb("FILE    TXT"));
        Assert.True(DosNames.MatchesTemplate("FILE    TXT", "????????TXT"));
        Assert.True(DosNames.MatchesTemplate("FILE    TXT", "F??????????"));
        Assert.False(DosNames.MatchesTemplate("FILE    TXT", "????????COM"));
    }

    [Fact]
    public void LongNamesGetStableShortNames()
    {
        File.WriteAllText(Path.Combine(_dir, "Mi documento largo.txt"), "a");
        File.WriteAllText(Path.Combine(_dir, "Mi documento otro.txt"), "b");
        File.WriteAllText(Path.Combine(_dir, "corto.txt"), "c");
        File.WriteAllText(Path.Combine(_dir, "pagina.html"), "d");
        var drive = new HostDrive('P', _dir, readOnly: false);

        var names = drive.List(_dir).Select(e => e.ShortName).ToList();
        Assert.Equal(["CORTO.TXT", "MIDOCU~1.TXT", "MIDOCU~2.TXT", "PAGINA~1.HTM"], names);
        Assert.Equal(names, drive.List(_dir).Select(e => e.ShortName)); // estables entre llamadas
        Assert.Equal(Path.Combine(_dir, "Mi documento otro.txt"), drive.Resolve(@"\MIDOCU~2.TXT").Entry!.HostPath);
    }

    [Fact]
    public void ResolvesSubdirectoriesAndDotDot()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "Juegos", "Arcade"));
        File.WriteAllText(Path.Combine(_dir, "Juegos", "Arcade", "pac.exe"), "x");
        var drive = new HostDrive('P', _dir, readOnly: false);

        Assert.NotNull(drive.Resolve(@"\JUEGOS\ARCADE\PAC.EXE").Entry);
        Assert.NotNull(drive.Resolve(@"\JUEGOS\ARCADE\..\ARCADE\PAC.EXE").Entry);
        Assert.Equal(DosError.PathNotFound, drive.Resolve(@"\NOEXISTE\PAC.EXE").Error);
        Assert.Equal(DosError.FileNotFound, drive.Resolve(@"\JUEGOS\NADA.EXE").Error);

        var sub = drive.List(Path.Combine(_dir, "Juegos"));
        Assert.Equal([".", "..", "ARCADE"], sub.Select(e => e.ShortName));
    }

    [Fact]
    public void DosDateTimeRoundTrip()
    {
        var t = new DateTime(1994, 5, 31, 23, 59, 58);
        Assert.Equal(t, DosNames.FromDos(DosNames.ToDosDate(t), DosNames.ToDosTime(t)));
    }

    [SkippableImageFact("hd622.img")]
    public void AutoexecPatcher_RemovesDoskeyAddedByOlderVersions()
    {
        using var disk = DiskImage.Open(TestImages.Path("hd622.img"), DiskWriteMode.Discard);
        var volume = FatVolume.Open(disk)!;
        string original = System.Text.Encoding.ASCII.GetString(volume.ReadFile(@"\AUTOEXEC.BAT")!);
        volume.OverwriteFile(@"\AUTOEXEC.BAT", System.Text.Encoding.ASCII.GetBytes(original + AutoexecPatcher.DoskeyLine + "\r\n"));
        string Autoexec() => System.Text.Encoding.ASCII.GetString(FatVolume.Open(disk)!.ReadFile(@"\AUTOEXEC.BAT")!);

        Assert.NotNull(AutoexecPatcher.RemoveDoskey(disk));
        Assert.DoesNotContain(AutoexecPatcher.DoskeyLine, Autoexec());
        Assert.Contains("KEYB SP", Autoexec()); // el resto se conserva
        Assert.Null(AutoexecPatcher.RemoveDoskey(disk));
    }

    [SkippableImageFact("hd622.img")]
    public void ConfigSysPatcher_AddsLastDriveOnlyOnce()
    {
        using var disk = DiskImage.Open(TestImages.Path("hd622.img"), DiskWriteMode.Discard);
        Assert.NotNull(ConfigSysPatcher.EnsureLastDrive(disk, 'P'));
        Assert.Null(ConfigSysPatcher.EnsureLastDrive(disk, 'R')); // ya es Z
        string config = System.Text.Encoding.ASCII.GetString(FatVolume.Open(disk)!.ReadFile(@"\CONFIG.SYS")!);
        Assert.Contains("LASTDRIVE=Z", config);
        Assert.Contains("HIMEM.SYS", config); // el resto se conserva
    }
}
