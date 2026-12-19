using System.Runtime.InteropServices;
using System.Text;

namespace Emu.Hardware.Audio;

/// <summary>Generadores de SoundFont 2 (los que usa el sintetizador; el número es el del formato).</summary>
enum SfGen
{
    StartOffset = 0, EndOffset = 1, LoopStartOffset = 2, LoopEndOffset = 3, StartCoarse = 4,
    ModLfoToPitch = 5, VibLfoToPitch = 6, ModEnvToPitch = 7, FilterCutoff = 8, FilterQ = 9, ModLfoToFilter = 10, ModEnvToFilter = 11,
    EndCoarse = 12, ModLfoToVolume = 13, ChorusSend = 15, ReverbSend = 16, Pan = 17,
    ModLfoDelay = 21, ModLfoFrequency = 22, VibLfoDelay = 23, VibLfoFrequency = 24,
    ModEnvDelay = 25, ModEnvAttack = 26, ModEnvHold = 27, ModEnvDecay = 28, ModEnvSustain = 29, ModEnvRelease = 30,
    KeyToModEnvHold = 31, KeyToModEnvDecay = 32,
    VolEnvDelay = 33, VolEnvAttack = 34, VolEnvHold = 35, VolEnvDecay = 36, VolEnvSustain = 37, VolEnvRelease = 38,
    KeyToVolEnvHold = 39, KeyToVolEnvDecay = 40,
    Instrument = 41, KeyRange = 43, VelocityRange = 44, LoopStartCoarse = 45, KeyNumber = 46, Velocity = 47, Attenuation = 48,
    LoopEndCoarse = 50, CoarseTune = 51, FineTune = 52, SampleId = 53, SampleModes = 54, ScaleTuning = 56, ExclusiveClass = 57,
    RootKey = 58, Count = 61,
}

/// <summary>Muestra de una SoundFont; las posiciones son índices en <see cref="SoundFont.Samples"/>.</summary>
sealed record SfSample(int Start, int End, int LoopStart, int LoopEnd, int Rate, int RootKey, int Correction);

/// <summary>Zona que suena con unas teclas y fuerzas, con los generadores del instrumento y del preset ya sumados.</summary>
sealed record SfRegion(SfSample Sample, int[] Gen, int KeyLow, int KeyHigh, int VelocityLow, int VelocityHigh)
{
    public int this[SfGen g] => Gen[(int)g];
    public bool Matches(int key, int velocity) => key >= KeyLow && key <= KeyHigh && velocity >= VelocityLow && velocity <= VelocityHigh;
}

/// <summary>Instrumento de una SoundFont tal y como lo elige un cambio de programa MIDI.</summary>
public sealed class SfPreset
{
    internal SfPreset(string name, int bank, int program, SfRegion[] regions) => (Name, Bank, Program, Regions) = (name, bank, program, regions);

    public string Name { get; }
    /// <summary>Banco; el 128 son las baterías.</summary>
    public int Bank { get; }
    public int Program { get; }
    internal SfRegion[] Regions { get; }
}

/// <summary>
/// Banco de instrumentos SoundFont 2 (.sf2) leído entero en memoria. Las muestras de 24 bits se usan a 16, y los
/// moduladores propios del banco no se tienen en cuenta (sí los que el formato define por omisión: ver
/// <see cref="SoundFontSynth"/>). Las .sf3, con las muestras comprimidas en OGG, no se admiten.
/// </summary>
public sealed class SoundFont
{
    readonly Dictionary<(int Bank, int Program), SfPreset> _presets = [];

    public string Name { get; private set; } = "";
    public IReadOnlyCollection<SfPreset> Presets => _presets.Values;
    internal short[] Samples { get; private set; } = [];

    public static SoundFont Load(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        return Load(file);
    }

    public static SoundFont Load(Stream stream)
    {
        try
        {
            var font = new SoundFont();
            font.Read(stream);
            return font;
        }
        catch (Exception ex) when (ex is EndOfStreamException or IndexOutOfRangeException or ArgumentException or OverflowException)
        {
            throw new InvalidDataException(T("El fichero SoundFont está dañado."), ex);
        }
    }

    /// <summary>
    /// Instrumento para un banco y programa. Si el banco no lo tiene se usa el del banco 0 (o la batería estándar), como
    /// hacen los sintetizadores con las variaciones que no conocen.
    /// </summary>
    public SfPreset? Find(int bank, int program, bool drums)
    {
        if (drums)
            return _presets.GetValueOrDefault((128, program)) ?? _presets.GetValueOrDefault((128, 0))
                ?? _presets.Values.FirstOrDefault(p => p.Bank == 128);
        return _presets.GetValueOrDefault((bank, program)) ?? _presets.GetValueOrDefault((0, program))
            ?? _presets.GetValueOrDefault((0, 0)) ?? _presets.Values.FirstOrDefault(p => p.Bank != 128);
    }

    void Read(Stream stream)
    {
        using var r = new BinaryReader(stream, Encoding.Latin1, leaveOpen: true);
        if (stream.Length < 12 || Id(r) != "RIFF") throw new InvalidDataException(T("No es un fichero SoundFont (.sf2)."));
        long end = Math.Min(stream.Length, r.ReadUInt32() + 8L);
        if (Id(r) != "sfbk") throw new InvalidDataException(T("No es un fichero SoundFont (.sf2)."));

        var tables = new Dictionary<string, byte[]>();
        while (stream.Position + 8 <= end)
        {
            string id = Id(r);
            uint listSize = r.ReadUInt32();
            long next = stream.Position + Padded(listSize);
            if (id == "LIST")
            {
                string list = Id(r);
                while (stream.Position + 8 <= Math.Min(next, end))
                {
                    string chunk = Id(r);
                    uint size = r.ReadUInt32();
                    if (size > stream.Length - stream.Position) throw new EndOfStreamException();
                    long after = stream.Position + Padded(size);
                    if (list == "sdta" && chunk == "smpl")
                    {
                        Samples = new short[size / 2];
                        stream.ReadExactly(MemoryMarshal.AsBytes(Samples.AsSpan()));
                    }
                    else if (list == "pdta" || chunk == "INAM") tables[chunk] = r.ReadBytes(checked((int)size));
                    stream.Position = after;
                }
            }
            stream.Position = next;
        }
        if (Samples.Length == 0) throw new InvalidDataException(T("La SoundFont no tiene muestras de sonido."));
        Name = tables.TryGetValue("INAM", out var name) ? Text(name) : "";
        Build(tables);
        if (_presets.Count == 0) throw new InvalidDataException(T("La SoundFont no tiene instrumentos."));
    }

    static long Padded(uint size) => size + (size & 1L);
    static string Id(BinaryReader r) => Encoding.Latin1.GetString(r.ReadBytes(4));

    static string Text(ReadOnlySpan<byte> bytes)
    {
        int zero = bytes.IndexOf((byte)0);
        return Encoding.Latin1.GetString(zero >= 0 ? bytes[..zero] : bytes).Trim();
    }

    /// <summary>Zona sin combinar: generadores presentes (null el que no está).</summary>
    sealed class Zone
    {
        public readonly int?[] Gen = new int?[(int)SfGen.Count];
        public int? this[SfGen g] => Gen[(int)g];
        public (int Low, int High) Range(SfGen g, Zone? global)
        {
            int v = this[g] ?? global?[g] ?? 0x7F00;
            return (v & 0xFF, v >> 8 & 0xFF);
        }
    }

    static int U16(byte[] t, int at) => t[at] | t[at + 1] << 8;

    static List<Zone> Zones(byte[] bags, byte[] gens, int first, int last)
    {
        var zones = new List<Zone>();
        for (int b = first; b < last; b++)
        {
            var zone = new Zone();
            int from = U16(bags, b * 4), to = U16(bags, b * 4 + 4);
            for (int g = from; g < to; g++)
            {
                int op = U16(gens, g * 4);
                if (op >= (int)SfGen.Count) continue;
                bool unsigned = (SfGen)op is SfGen.KeyRange or SfGen.VelocityRange or SfGen.Instrument or SfGen.SampleId;
                zone.Gen[op] = unsigned ? U16(gens, g * 4 + 2) : (short)U16(gens, g * 4 + 2);
            }
            zones.Add(zone);
        }
        return zones;
    }

    void Build(Dictionary<string, byte[]> tables)
    {
        byte[] Table(string id) => tables.GetValueOrDefault(id) ?? throw new InvalidDataException(T($"A la SoundFont le falta la tabla {id}."));
        byte[] phdr = Table("phdr"), pbag = Table("pbag"), pgen = Table("pgen"), inst = Table("inst"), ibag = Table("ibag"), igen = Table("igen"), shdr = Table("shdr");

        // Cada tabla acaba con un registro de cierre que no cuenta
        var samples = new SfSample?[Math.Max(0, shdr.Length / 46 - 1)];
        for (int i = 0; i < samples.Length; i++)
        {
            int at = i * 46;
            int Position(int offset) => (int)Math.Min(BitConverter.ToUInt32(shdr, at + offset), (uint)Samples.Length);
            int type = U16(shdr, at + 44);
            if ((type & 0x8000) != 0) continue; // en la ROM de una tarjeta
            if ((type & 0x10) != 0) throw new InvalidDataException(T("Las SoundFont con muestras comprimidas (.sf3) no se admiten: hace falta una .sf2."));
            int start = Position(20), end = Position(24), rate = (int)BitConverter.ToUInt32(shdr, at + 36);
            if (end <= start || rate <= 0) continue;
            int root = shdr[at + 40];
            samples[i] = new SfSample(start, end, Position(28), Position(32), rate, root > 127 ? 60 : root, (sbyte)shdr[at + 41]);
        }

        var instruments = new List<Zone>[Math.Max(0, inst.Length / 22 - 1)];
        for (int i = 0; i < instruments.Length; i++) instruments[i] = Zones(ibag, igen, U16(inst, i * 22 + 20), U16(inst, i * 22 + 42));

        for (int p = 0; p < phdr.Length / 38 - 1; p++)
        {
            int at = p * 38;
            int program = U16(phdr, at + 20), bank = U16(phdr, at + 22);
            var regions = new List<SfRegion>();
            var zones = Zones(pbag, pgen, U16(phdr, at + 24), U16(phdr, at + 38 + 24));
            // Si la primera zona no tiene instrumento (o muestra), es la global: vale para las demás
            var presetGlobal = zones.Count > 0 && zones[0][SfGen.Instrument] is null ? zones[0] : null;
            foreach (var pz in zones)
            {
                if (pz[SfGen.Instrument] is not { } index || index >= instruments.Length) continue;
                var instrument = instruments[index];
                var global = instrument.Count > 0 && instrument[0][SfGen.SampleId] is null ? instrument[0] : null;
                foreach (var iz in instrument)
                {
                    if (iz[SfGen.SampleId] is not { } id || id >= samples.Length || samples[id] is not { } sample) continue;
                    var (pk, ik) = (pz.Range(SfGen.KeyRange, presetGlobal), iz.Range(SfGen.KeyRange, global));
                    var (pv, iv) = (pz.Range(SfGen.VelocityRange, presetGlobal), iz.Range(SfGen.VelocityRange, global));
                    int keyLow = Math.Max(pk.Low, ik.Low), keyHigh = Math.Min(pk.High, ik.High);
                    int velLow = Math.Max(pv.Low, iv.Low), velHigh = Math.Min(pv.High, iv.High);
                    if (keyLow > keyHigh || velLow > velHigh) continue;
                    var gen = new int[(int)SfGen.Count];
                    for (int g = 0; g < gen.Length; g++)
                    {
                        gen[g] = iz.Gen[g] ?? global?.Gen[g] ?? Default((SfGen)g);
                        if (IsPresetGenerator((SfGen)g)) gen[g] += pz.Gen[g] ?? presetGlobal?.Gen[g] ?? 0;
                    }
                    regions.Add(new SfRegion(sample, gen, keyLow, keyHigh, velLow, velHigh));
                }
            }
            if (regions.Count > 0) _presets.TryAdd((bank, program), new SfPreset(Text(phdr.AsSpan(at, 20)), bank, program, [.. regions]));
        }
    }

    static int Default(SfGen g) => g switch
    {
        SfGen.FilterCutoff => 13_500,
        SfGen.ModLfoDelay or SfGen.VibLfoDelay or SfGen.ModEnvDelay or SfGen.ModEnvAttack or SfGen.ModEnvHold or SfGen.ModEnvDecay or SfGen.ModEnvRelease
            or SfGen.VolEnvDelay or SfGen.VolEnvAttack or SfGen.VolEnvHold or SfGen.VolEnvDecay or SfGen.VolEnvRelease => -12_000,
        SfGen.KeyNumber or SfGen.Velocity or SfGen.RootKey => -1,
        SfGen.ScaleTuning => 100,
        _ => 0,
    };

    /// <summary>Los que un preset puede sumar al instrumento (no los de la muestra ni los que fijan una tecla).</summary>
    static bool IsPresetGenerator(SfGen g) => g is not (SfGen.StartOffset or SfGen.EndOffset or SfGen.LoopStartOffset or SfGen.LoopEndOffset
        or SfGen.StartCoarse or SfGen.EndCoarse or SfGen.LoopStartCoarse or SfGen.LoopEndCoarse or SfGen.KeyNumber or SfGen.Velocity
        or SfGen.SampleModes or SfGen.ExclusiveClass or SfGen.RootKey or SfGen.KeyRange or SfGen.VelocityRange or SfGen.Instrument or SfGen.SampleId);
}
