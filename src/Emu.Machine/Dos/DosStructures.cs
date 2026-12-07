using System.Text;

namespace Emu.Machine.Dos;

/// <summary>
/// Localiza las estructuras internas de MS-DOS 3.1-6.22 en la memoria emulada sin llamar a DOS:
/// la "List of Lists" (SYSVARS) se encuentra por la cabecera del dispositivo NUL, que está en LoL+22h;
/// la LoL está en DOS_DS:0026h. El área de datos intercambiable (SDA) está en DOS_DS:0320h en DOS 4.0+
/// y en DOS_DS:02CEh en DOS 3.x, donde además las entradas de la CDS miden 51h bytes en vez de 58h.
/// </summary>
public sealed class DosStructures
{
    const int CdsEntrySize4 = 0x58, CdsEntrySize3 = 0x51;

    readonly Func<uint, byte> _read;

    DosStructures(Func<uint, byte> read, uint lol)
    {
        _read = read;
        ListOfLists = lol;
        DosDataSegment = (ushort)((lol - 0x26) >> 4);
    }

    /// <summary>Dirección lineal de la List of Lists.</summary>
    public uint ListOfLists { get; }

    /// <summary>Segmento de datos del núcleo de DOS.</summary>
    public ushort DosDataSegment { get; }

    bool? _isDos3;

    /// <summary>
    /// DOS 3.x: se reconoce por la CDS, cuya segunda entrada ("B:\") empieza 51h bytes después de la primera.
    /// Hasta que DOS crea la CDS se supone DOS 4.0+.
    /// </summary>
    public bool IsDos3
    {
        get
        {
            if (_isDos3 is bool known) return known;
            uint cds = CdsTable;
            if (cds == 0) return false;
            bool dos3 = _read(cds) == 'A' && _read(cds + CdsEntrySize3) == 'B' && _read(cds + CdsEntrySize3 + 1) == ':';
            _isDos3 = dos3;
            return dos3;
        }
    }

    public int CdsEntrySize => IsDos3 ? CdsEntrySize3 : CdsEntrySize4;

    /// <summary>Dirección lineal del área de datos intercambiable.</summary>
    public uint Sda => ((uint)DosDataSegment << 4) + (IsDos3 ? 0x2CEu : 0x320u);

    /// <summary>
    /// Dirección de un campo del SDA dado su desplazamiento en DOS 4.0+. En DOS 3.x los campos desde los
    /// nombres de fichero están 0Ch bytes antes y, tras la copia de la CDS de la unidad actual (7 bytes más
    /// corta), 13h bytes antes.
    /// </summary>
    public uint SdaField(uint dos4Offset)
    {
        if (!IsDos3 || dos4Offset < 0x9E) return Sda + dos4Offset;
        return Sda + dos4Offset - (dos4Offset < 0x22B ? 0x0Cu : 0x13u);
    }

    public int LastDrive => _read(ListOfLists + 0x21);

    /// <summary>Dirección lineal de la tabla CDS (0 si DOS aún no la ha creado).</summary>
    public uint CdsTable
    {
        get
        {
            uint far = Read32(ListOfLists + 0x16);
            if (far == 0 || far == 0xFFFFFFFF) return 0;
            return ((far >> 16) << 4) + (far & 0xFFFF);
        }
    }

    public uint CdsEntry(int drive) => CdsTable + (uint)(drive * CdsEntrySize);

    uint Read32(uint a) => (uint)(_read(a) | _read(a + 1) << 8 | _read(a + 2) << 16 | _read(a + 3) << 24);

    /// <summary>
    /// Busca la cabecera "NUL     " (atributo 8004h) en el primer MB y valida la LoL alrededor.
    /// Devuelve null si DOS todavía no está cargado.
    /// </summary>
    public static DosStructures? Find(Func<uint, byte> read)
    {
        ReadOnlySpan<byte> name = "NUL     "u8;
        for (uint a = 0x500; a < 0xA0000 - 16; a++)
        {
            if (read(a) != (byte)'N' || read(a + 1) != (byte)'U' || read(a + 2) != (byte)'L') continue;
            bool match = true;
            for (int i = 3; i < 8 && match; i++) match = read(a + (uint)i) == name[i];
            if (!match) continue;

            uint header = a - 0x0A;
            if (read(header + 4) != 0x04 || read(header + 5) != 0x80) continue; // atributo de NUL
            uint lol = header - 0x22;
            if (((lol - 0x26) & 0x0F) != 0) continue;                          // LoL en DOS_DS:0026h

            var dos = new DosStructures(read, lol);
            int last = dos.LastDrive;
            if (last is < 1 or > 32) continue;
            return dos;
        }
        return null;
    }

    /// <summary>PSP del proceso en curso (SDA+10h; igual en DOS 3.x y 4+).</summary>
    public ushort CurrentPsp => (ushort)(_read(Sda + 0x10) | _read(Sda + 0x11) << 8);

    /// <summary>
    /// Nombre (sin ruta ni extensión, en mayúsculas) del programa en curso: la ruta que DOS 3+ deja detrás del entorno
    /// del PSP. Null si no se puede leer.
    /// </summary>
    public string? CurrentProgramName()
    {
        uint psp = (uint)CurrentPsp << 4;
        if (psp == 0) return null;
        uint env = (uint)(_read(psp + 0x2C) | _read(psp + 0x2D) << 8) << 4;
        if (env == 0) return null;
        uint a = env;
        for (int guard = 0; guard < 32768 && !(_read(a) == 0 && _read(a + 1) == 0); guard++) a++;
        a += 2; // fin del entorno
        if ((_read(a) | _read(a + 1) << 8) == 0) return null; // sin ruta del programa
        a += 2;
        var path = new StringBuilder();
        for (int i = 0; i < 128 && _read(a + (uint)i) is var c and not 0; i++) path.Append((char)c);
        string name = path.ToString();
        int slash = Math.Max(name.LastIndexOf('\\'), name.LastIndexOf(':'));
        name = name[(slash + 1)..];
        int dot = name.IndexOf('.');
        return (dot >= 0 ? name[..dot] : name).ToUpperInvariant() is { Length: > 0 } result ? result : null;
    }

    public string Describe()
    {
        var sb = new StringBuilder();
        sb.Append($"LoL {DosDataSegment:X4}:0026 (lineal {ListOfLists:X5}), LASTDRIVE={LastDrive} ({(char)('A' + LastDrive - 1)}:)");
        sb.Append($", CDS {CdsTable:X5} ({(IsDos3 ? "DOS 3.x" : "DOS 4.0+")})");
        sb.Append($", SDA {Sda:X5}: unidad actual {_read(Sda + 0x16)}, PSP {_read(Sda + 0x10) | _read(Sda + 0x11) << 8:X4}");
        return sb.ToString();
    }
}
