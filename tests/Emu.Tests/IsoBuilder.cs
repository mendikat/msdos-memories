using System.Text;

namespace Emu.Tests;

/// <summary>Genera imágenes ISO 9660 mínimas para las pruebas: un directorio raíz con ficheros y subdirectorios.</summary>
static class IsoBuilder
{
    const int Sector = 2048;

    /// <summary>
    /// Crea la imagen. <paramref name="files"/>: rutas tipo "SUB/HOLA.TXT" (un nivel de subdirectorio como mucho)
    /// y su contenido.
    /// </summary>
    public static void Write(string path, string label, IReadOnlyDictionary<string, byte[]> files)
    {
        var dirs = files.Keys.Where(k => k.Contains('/')).Select(k => k[..k.IndexOf('/')]).Distinct().OrderBy(d => d).ToList();
        // Sectores: 16 PVD, 17 terminador, 18 raíz, 19.. subdirectorios, luego ficheros
        uint rootSector = 18;
        var dirSector = dirs.Select((d, i) => (d, s: rootSector + 1 + (uint)i)).ToDictionary(x => x.d, x => x.s);
        uint next = rootSector + 1 + (uint)dirs.Count;
        var fileSector = new Dictionary<string, uint>();
        foreach (var (name, data) in files)
        {
            fileSector[name] = next;
            next += (uint)Math.Max(1, (data.Length + Sector - 1) / Sector);
        }
        uint total = next;
        var image = new byte[total * Sector];

        var date = new DateTime(1995, 6, 15, 12, 30, 0);
        byte[] Record(string name, uint extent, uint size, bool directory)
        {
            byte[] nameBytes = name switch { "." => [0], ".." => [1], _ => Encoding.ASCII.GetBytes(name) };
            int length = 33 + nameBytes.Length;
            if (length % 2 == 1) length++;
            var r = new byte[length];
            r[0] = (byte)length;
            BothEndian32(r, 2, extent);
            BothEndian32(r, 10, size);
            r[18] = (byte)(date.Year - 1900); r[19] = (byte)date.Month; r[20] = (byte)date.Day;
            r[21] = (byte)date.Hour; r[22] = (byte)date.Minute; r[23] = (byte)date.Second;
            r[25] = directory ? (byte)0x02 : (byte)0;
            r[28] = 1; r[31] = 1; // volumen 1 de 1
            r[32] = (byte)nameBytes.Length;
            nameBytes.CopyTo(r, 33);
            return r;
        }
        void WriteDirectory(uint sector, uint parent, IEnumerable<byte[]> records)
        {
            int p = (int)(sector * Sector);
            foreach (var r in new[] { Record(".", sector, Sector, true), Record("..", parent, Sector, true) }.Concat(records))
            {
                r.CopyTo(image, p);
                p += r.Length;
            }
        }

        var rootRecords = dirs.Select(d => Record(d, dirSector[d], Sector, true))
            .Concat(files.Keys.Where(k => !k.Contains('/')).Select(k => Record(k + ";1", fileSector[k], (uint)files[k].Length, false)));
        WriteDirectory(rootSector, rootSector, rootRecords);
        foreach (var d in dirs)
        {
            var inside = files.Keys.Where(k => k.StartsWith(d + "/"))
                .Select(k => Record(k[(d.Length + 1)..] + ";1", fileSector[k], (uint)files[k].Length, false));
            WriteDirectory(dirSector[d], rootSector, inside);
        }
        foreach (var (name, data) in files) data.CopyTo(image, fileSector[name] * Sector);

        // Descriptor de volumen principal
        int pvd = 16 * Sector;
        image[pvd] = 1;
        Encoding.ASCII.GetBytes("CD001").CopyTo(image, pvd + 1);
        image[pvd + 6] = 1;
        Encoding.ASCII.GetBytes(label.PadRight(32)).CopyTo(image, pvd + 40);
        BothEndian32(image, pvd + 80, total);
        image[pvd + 128] = 0x00; image[pvd + 129] = 0x08; image[pvd + 130] = 0x08; image[pvd + 131] = 0x00; // 2048
        Record(".", rootSector, Sector, true).AsSpan(0, 34).CopyTo(image.AsSpan(pvd + 156));
        Encoding.ASCII.GetBytes("COPYRIGH.TXT".PadRight(37)).CopyTo(image, pvd + 702);
        // Terminador
        int end = 17 * Sector;
        image[end] = 255;
        Encoding.ASCII.GetBytes("CD001").CopyTo(image, end + 1);
        image[end + 6] = 1;

        File.WriteAllBytes(path, image);
    }

    static void BothEndian32(byte[] b, int at, uint value)
    {
        BitConverter.GetBytes(value).CopyTo(b, at);
        b[at + 4] = (byte)(value >> 24); b[at + 5] = (byte)(value >> 16); b[at + 6] = (byte)(value >> 8); b[at + 7] = (byte)value;
    }
}
