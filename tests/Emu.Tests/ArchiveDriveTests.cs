using System.IO.Compression;
using Emu.Storage;

namespace Emu.Tests;

public class ArchiveDriveTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "emu-zip-" + Guid.NewGuid().ToString("N"));

    public ArchiveDriveTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    string MakeZip(string name, params (string Key, string Text)[] entries)
    {
        string path = Path.Combine(_dir, name);
        File.Delete(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (key, text) in entries)
            using (var writer = new StreamWriter(zip.CreateEntry(key).Open())) writer.Write(text);
        return path;
    }

    [Fact]
    public void Prepare_ExtractsOnce_KeepsSavedFiles_AndReExtractsWhenTheZipChanges()
    {
        string cache = Path.Combine(_dir, "cache");
        string zip = MakeZip("Juego Uno.zip", ("JUEGO/JUEGO.EXE", "v1"), ("JUEGO/DATOS/NIVEL1.DAT", "n1"), ("../fuera.txt", "x"));

        string folder = ArchiveDrive.Prepare(zip, cache);
        Assert.StartsWith(Path.Combine(cache, "Juego Uno-"), folder);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(folder, "JUEGO", "JUEGO.EXE")));
        Assert.Equal("n1", File.ReadAllText(Path.Combine(folder, "JUEGO", "DATOS", "NIVEL1.DAT")));
        Assert.False(File.Exists(Path.Combine(cache, "fuera.txt"))); // no se sale de la carpeta

        // El juego guarda partida y cambia un fichero: una segunda vez no se extrae de nuevo
        File.WriteAllText(Path.Combine(folder, "JUEGO", "SAVE1.SAV"), "partida");
        File.WriteAllText(Path.Combine(folder, "JUEGO", "JUEGO.EXE"), "cambiado");
        Assert.Equal(folder, ArchiveDrive.Prepare(zip, cache));
        Assert.Equal("cambiado", File.ReadAllText(Path.Combine(folder, "JUEGO", "JUEGO.EXE")));

        // El zip cambia: se vuelven a extraer sus ficheros y la partida se conserva
        MakeZip("Juego Uno.zip", ("JUEGO/JUEGO.EXE", "v2"));
        File.SetLastWriteTimeUtc(zip, DateTime.UtcNow.AddMinutes(1));
        ArchiveDrive.Prepare(zip, cache);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(folder, "JUEGO", "JUEGO.EXE")));
        Assert.Equal("partida", File.ReadAllText(Path.Combine(folder, "JUEGO", "SAVE1.SAV")));

        ArchiveDrive.Delete(zip, cache);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void IsArchive_RecognisesCompressedFilesOnly()
    {
        Assert.True(ArchiveDrive.IsArchive(@"C:\juegos\doom.zip"));
        Assert.True(ArchiveDrive.IsArchive(@"C:\juegos\doom.7z"));
        Assert.False(ArchiveDrive.IsArchive(@"C:\juegos\doom"));
        Assert.False(ArchiveDrive.IsArchive(@"C:\juegos\disk1.img"));
    }
}
