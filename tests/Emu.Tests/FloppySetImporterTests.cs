using System.IO.Compression;
using Emu.Storage;

namespace Emu.Tests;

public class FloppySetImporterTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), $"floppy-import-{Guid.NewGuid():N}");

    public FloppySetImporterTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    static byte[] Floppy(byte marker, int size = 1474560)
    {
        var data = new byte[size];
        data[0] = 0xEB;
        data[100] = marker;
        return data;
    }

    static void Add(ZipArchive zip, string name, byte[] data)
    {
        using var s = zip.CreateEntry(name).Open();
        s.Write(data);
    }

    [Theory]
    [InlineData("Microsoft MS-DOS 6.22 [Spanish] (3.5)", "6.22", "español", null)]
    [InlineData("Microsoft DOS 6.22 (Upgrade) (3.5)", "6.22", null, "Upgrade")]
    [InlineData("Microsoft MS-DOS 5.0 [German] (3.5-1.44mb)", "5.0", "alemán", null)]
    [InlineData("Microsoft MS-DOS 6.22 Supplemental Disk (3.5)", "6.22", null, "Supplemental")]
    [InlineData("Microsoft MS-DOS 6.22 Plus Enhanced Tools (3.5)", "6.22", null, null)]
    [InlineData("Microsoft MS-DOS 3.31 (Compaq) (5.25-360k)", "3.31", null, null)]
    [InlineData("mis disquetes", null, null, null)]
    public void ParseName_ReadsVersionLanguageAndEdition(string name, string? version, string? language, string? extra)
    {
        var parsed = FloppySetImporter.ParseName(name);
        Assert.Equal((version, language, extra), parsed);
    }

    [Fact]
    public void Import_Zip_KeepsOnlyFloppies_InNaturalOrder_IncludingNestedArchives()
    {
        string archive = Path.Combine(_dir, "Microsoft MS-DOS 6.22 [Spanish] (3.5).zip");
        var nested = new MemoryStream();
        using (var inner = new ZipArchive(nested, ZipArchiveMode.Create, leaveOpen: true)) Add(inner, "DISK10.IMG", Floppy(10, 737280));
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            Add(zip, "dos622/Disk2.img", Floppy(2));
            Add(zip, "dos622/Disk1.img", Floppy(1));
            Add(zip, "dos622/README.TXT", "hola"u8.ToArray());
            Add(zip, "dos622/Disk3.ima", Floppy(3));
            Add(zip, "extra.zip", nested.ToArray());
        }

        var set = FloppySetImporter.Import([archive], Path.Combine(_dir, "out"));

        Assert.Equal("MS-DOS 6.22 (español)", set.DisplayName);
        Assert.Equal(["Disk1.img", "Disk2.img", "Disk3.ima", "DISK10.IMG"], set.Images.Select(Path.GetFileName));
        Assert.Equal([1, 2, 3, 10], set.Images.Select(p => (int)File.ReadAllBytes(p)[100]));
        Assert.All(set.Images, p => Assert.StartsWith(set.Directory, p));
    }

    [Fact]
    public void Import_LooseImages_AndFolder()
    {
        string folder = Path.Combine(_dir, "MS-DOS 5.0");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "disk2.img"), Floppy(2, 1228800));
        File.WriteAllBytes(Path.Combine(folder, "disk1.img"), Floppy(1, 1228800));

        var fromFolder = FloppySetImporter.Import([folder], Path.Combine(_dir, "out"));
        Assert.Equal("MS-DOS 5.0", fromFolder.DisplayName);
        Assert.Equal(2, fromFolder.Images.Count);

        var loose = FloppySetImporter.Import([Path.Combine(folder, "disk2.img"), Path.Combine(folder, "disk1.img")], Path.Combine(_dir, "out"));
        Assert.Equal(["disk1.img", "disk2.img"], loose.Images.Select(Path.GetFileName));
        Assert.NotEqual(fromFolder.Directory, loose.Directory);
    }

    [Fact]
    public void Import_WithoutFloppies_Throws_AndLeavesNothingBehind()
    {
        string archive = Path.Combine(_dir, "vacio.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create)) Add(zip, "README.TXT", "nada"u8.ToArray());

        string output = Path.Combine(_dir, "out");
        Assert.Throws<InvalidDataException>(() => FloppySetImporter.Import([archive], output));
        Assert.Empty(Directory.Exists(output) ? Directory.GetDirectories(output) : []);
    }
}
