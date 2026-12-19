using System.Globalization;
using System.Text;

namespace Emu.HostFs;

/// <summary>Pista de un CD. <see cref="Start"/> es el sector lógico de su INDEX 01 (el 0 es el minuto 00:02:00).</summary>
public sealed record CdTrack(int Number, bool IsAudio, uint Start, uint End)
{
    /// <summary>Primer sector que no es de la pista.</summary>
    public uint Length => End - Start;
}

/// <summary>Tramo de sectores consecutivos del CD que están seguidos en un fichero.</summary>
sealed record CdExtent(uint Start, uint Count, string File, long Offset, int SectorSize, int DataOffset, bool IsAudio, bool SwapBytes);

/// <summary>
/// Hoja .CUE: qué pistas tiene el CD y en qué ficheros están. Admite FILE ... BINARY, MOTOROLA y WAVE (44,1 kHz, 16 bits,
/// estéreo), pistas AUDIO, MODE1/2048, MODE1/2352, MODE2/2336 y MODE2/2352, varios ficheros, INDEX 00, PREGAP y POSTGAP.
/// </summary>
sealed class CueSheet
{
    public List<CdTrack> Tracks { get; } = [];
    public List<CdExtent> Extents { get; } = [];
    public uint TotalSectors { get; private set; }

    sealed class RawTrack
    {
        public int Number;
        public string Type = "";
        public string File = "";
        public string Format = "";
        public int Pregap, Postgap;
        public int? Index0, Index1;
        public int First => Index0 ?? Index1!.Value;
    }

    public static CueSheet Load(string cuePath)
    {
        var raw = Parse(cuePath);
        if (raw.Count == 0) throw new InvalidDataException(T("La hoja .cue no tiene ninguna pista."));
        var sheet = new CueSheet();
        uint lba = 0; // sector del CD en el que empieza el fichero actual (con los huecos sin datos ya sumados)
        var starts = new List<(RawTrack Track, uint Start, uint End)>();

        for (int i = 0; i < raw.Count;)
        {
            // Todas las pistas del mismo fichero
            int next = i + 1;
            while (next < raw.Count && raw[next].File == raw[i].File) next++;
            var (offset, length, swap) = OpenData(raw[i]);
            long end = offset + length;
            uint shift = 0;
            int first = raw[i].First;
            if (first > 0) offset += (long)first * SectorLayout(raw[i].Type).Size; // datos sin pista al principio: fuera
            for (int k = i; k < next; k++)
            {
                var track = raw[k];
                var (size, dataOffset) = SectorLayout(track.Type);
                uint sectors = k + 1 < next
                    ? (uint)Math.Max(0, raw[k + 1].First - track.First)
                    : (uint)Math.Max(0, (end - offset) / size);
                sectors = (uint)Math.Min(sectors, Math.Max(0, (end - offset) / size));
                shift += (uint)track.Pregap;
                uint at = lba + (uint)(track.First - first) + shift;
                bool audio = track.Type == "AUDIO";
                if (sectors > 0) sheet.Extents.Add(new CdExtent(at, sectors, track.File, offset, size, dataOffset, audio, audio && swap));
                uint start = at + (uint)(track.Index1!.Value - track.First);
                starts.Add((track, start, at + sectors));
                offset += (long)sectors * size;
                shift += (uint)track.Postgap;
                if (k + 1 == next) lba = at + sectors + (uint)track.Postgap;
            }
            i = next;
        }
        sheet.TotalSectors = lba;
        foreach (var (track, start, end) in starts)
            sheet.Tracks.Add(new CdTrack(track.Number, track.Type == "AUDIO", start, Math.Max(start, end)));
        return sheet;
    }

    static List<RawTrack> Parse(string cuePath)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(cuePath))!;
        var tracks = new List<RawTrack>();
        string? file = null;
        string format = "";
        RawTrack? track = null;
        foreach (string line in ReadLines(cuePath))
        {
            var words = Words(line);
            if (words.Count == 0) continue;
            switch (words[0].ToUpperInvariant())
            {
                case "FILE" when words.Count >= 2:
                    file = Find(folder, words[1]);
                    format = words.Count > 2 ? words[^1].ToUpperInvariant() : "BINARY";
                    if (format is not ("BINARY" or "MOTOROLA" or "WAVE"))
                        throw new InvalidDataException(T($"Formato {format} no admitido en la hoja .cue: las pistas deben estar en BIN o WAV."));
                    track = null;
                    break;
                case "TRACK" when words.Count >= 3:
                    if (file is null) throw new InvalidDataException(T("La hoja .cue tiene una pista sin fichero."));
                    if (!int.TryParse(words[1], NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number is < 1 or > 99)
                        throw new InvalidDataException(T($"Número de pista no válido en la hoja .cue: {words[1]}"));
                    track = new RawTrack { Number = number, Type = words[2].ToUpperInvariant(), File = file, Format = format };
                    SectorLayout(track.Type); // valida el tipo
                    tracks.Add(track);
                    break;
                case "INDEX" when words.Count >= 3 && track != null:
                    if (words[1] is "00" or "0") track.Index0 = Frames(words[2]);
                    else if (words[1] is "01" or "1") track.Index1 = Frames(words[2]);
                    break;
                case "PREGAP" when words.Count >= 2 && track != null: track.Pregap = Frames(words[1]); break;
                case "POSTGAP" when words.Count >= 2 && track != null: track.Postgap = Frames(words[1]); break;
            }
        }
        foreach (var t in tracks)
            if (t.Index1 is null) throw new InvalidDataException(T($"La pista {t.Number} de la hoja .cue no tiene INDEX 01."));
        return tracks;
    }

    /// <summary>Las hojas antiguas están en la página de códigos de Windows, no en UTF-8: importa en los nombres con acentos.</summary>
    static string[] ReadLines(string path)
    {
        try { return File.ReadAllLines(path, new UTF8Encoding(false, throwOnInvalidBytes: true)); }
        catch (DecoderFallbackException) { return File.ReadAllLines(path, Encoding.Latin1); }
    }

    /// <summary>Fichero de datos junto a la .cue (muchas llevan una ruta absoluta del equipo donde se hicieron).</summary>
    static string Find(string folder, string name)
    {
        string direct = Path.Combine(folder, name);
        if (File.Exists(direct)) return direct;
        string local = Path.Combine(folder, Path.GetFileName(name.Replace('/', '\\')));
        return File.Exists(local) ? local : throw new FileNotFoundException(T($"No está el fichero {Path.GetFileName(name)} que indica la hoja .cue."), local);
    }

    static List<string> Words(string line)
    {
        var words = new List<string>();
        for (int i = 0; i < line.Length;)
        {
            if (char.IsWhiteSpace(line[i]) || line[i] == '\uFEFF') { i++; continue; }
            int end;
            if (line[i] == '"')
            {
                end = line.IndexOf('"', i + 1);
                if (end < 0) end = line.Length;
                words.Add(line[(i + 1)..end]);
                i = end + 1;
                continue;
            }
            end = i;
            while (end < line.Length && !char.IsWhiteSpace(line[end])) end++;
            words.Add(line[i..end]);
            i = end;
        }
        return words;
    }

    /// <summary>mm:ss:ff (75 marcos por segundo).</summary>
    static int Frames(string text)
    {
        var p = text.Split(':');
        if (p.Length != 3 || !int.TryParse(p[0], out int m) || !int.TryParse(p[1], out int s) || !int.TryParse(p[2], out int f) || m < 0 || s < 0 || f < 0)
            throw new InvalidDataException(T($"Tiempo no válido en la hoja .cue: {text}"));
        return (m * 60 + s) * 75 + f;
    }

    static (int Size, int DataOffset) SectorLayout(string type) => type switch
    {
        "AUDIO" => (2352, 0),
        "MODE1/2048" => (2048, 0),
        "MODE1/2352" => (2352, 16),
        "MODE2/2336" => (2336, 8),
        "MODE2/2352" => (2352, 24),
        _ => throw new InvalidDataException(T($"Tipo de pista no admitido en la hoja .cue: {type}")),
    };

    static (long Offset, long Length, bool Swap) OpenData(RawTrack track)
    {
        using var file = new FileStream(track.File, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (track.Format != "WAVE") return (0, file.Length, track.Format == "MOTOROLA");
        using var r = new BinaryReader(file);
        string name = Path.GetFileName(track.File);
        if (file.Length < 12 || r.ReadUInt32() != 0x46464952) throw new InvalidDataException(T($"{name} no es un WAV."));
        r.ReadUInt32();
        if (r.ReadUInt32() != 0x45564157) throw new InvalidDataException(T($"{name} no es un WAV."));
        bool format = false;
        while (file.Position + 8 <= file.Length)
        {
            uint id = r.ReadUInt32(), size = r.ReadUInt32();
            long next = file.Position + size + (size & 1);
            if (id == 0x20746D66) // "fmt "
            {
                int tag = r.ReadUInt16(), channels = r.ReadUInt16();
                uint rate = r.ReadUInt32();
                r.ReadUInt32();
                r.ReadUInt16();
                int bits = r.ReadUInt16();
                if (tag is not (1 or 0xFFFE) || channels != 2 || rate != 44_100 || bits != 16)
                    throw new InvalidDataException(T($"{name} debe ser un WAV sin comprimir de 44,1 kHz, 16 bits y estéreo."));
                format = true;
            }
            else if (id == 0x61746164) // "data"
            {
                if (!format) break;
                return (file.Position, Math.Min(size, file.Length - file.Position), false);
            }
            file.Position = next;
        }
        throw new InvalidDataException(T($"{name} no tiene datos de sonido."));
    }
}
