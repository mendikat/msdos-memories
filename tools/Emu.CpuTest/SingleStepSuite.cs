using System.IO.Compression;
using System.Text.Json;
using Emu.Core.Bus;
using Emu.Core.X86;

namespace Emu.CpuTest;

/// <summary>Un caso de la suite SingleStepTests (formato JSON v2).</summary>
public sealed class TestCase
{
    public string Name { get; set; } = "";
    public int[] Bytes { get; set; } = [];
    public TestState Initial { get; set; } = new();
    public TestState Final { get; set; } = new();
    public int Idx { get; set; }
}

public sealed class TestState
{
    public Dictionary<string, int> Regs { get; set; } = new();
    public int[][] Ram { get; set; } = [];
}

/// <summary>Entrada de metadata.json para un opcode (o una extensión /reg).</summary>
public sealed record OpcodeInfo(string Status, ushort FlagsMask);

public sealed record FileResult(string File, OpcodeInfo Info, int Passed, int Failed, IReadOnlyList<string> Failures);

/// <summary>RAM de 1 MB que recuerda qué direcciones se han escrito, para detectar escrituras indebidas.</summary>
sealed class TrackingRam : IMemoryDevice
{
    public readonly byte[] Data = new byte[0x100000];
    public readonly List<uint> Written = new();

    public byte Read(uint address) => Data[address];

    public void Write(uint address, byte value)
    {
        Data[address] = value;
        Written.Add(address);
    }
}

public static class SingleStepSuite
{
    static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    static readonly string[] RegNames = ["ax", "bx", "cx", "dx", "cs", "ss", "ds", "es", "sp", "bp", "si", "di", "ip", "flags"];

    public static Dictionary<string, OpcodeInfo> LoadMetadata(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var result = new Dictionary<string, OpcodeInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var op in doc.RootElement.GetProperty("opcodes").EnumerateObject())
        {
            result[op.Name] = Parse(op.Value);
            if (op.Value.TryGetProperty("reg", out var regs))
                foreach (var r in regs.EnumerateObject())
                    result[$"{op.Name}.{r.Name}"] = Parse(r.Value);
        }
        return result;

        static OpcodeInfo Parse(JsonElement e) => new(
            e.TryGetProperty("status", out var s) ? s.GetString() ?? "normal" : "normal",
            e.TryGetProperty("flags-mask", out var m) ? (ushort)m.GetInt32() : (ushort)0xFFFF);
    }

    /// <summary>Clave de metadatos a partir del nombre de fichero: "80.1.json.gz" → "80.1".</summary>
    public static string KeyOf(string file) => Path.GetFileName(file).Replace(".json.gz", "", StringComparison.OrdinalIgnoreCase);

    public static FileResult RunFile(string file, OpcodeInfo info, CpuModel model, int limit, int maxFailuresReported)
    {
        var ram = new TrackingRam();
        var memory = new MemoryBus(0, addressBits: 20);
        memory.Map(0, 0x100000, ram);
        var cpu = new Cpu(model, memory, new IoBus());

        int passed = 0, failed = 0;
        var failures = new List<string>();

        using var stream = new GZipStream(File.OpenRead(file), CompressionMode.Decompress);
        foreach (var test in JsonSerializer.DeserializeAsyncEnumerable<TestCase>(stream, JsonOptions).ToBlockingEnumerable())
        {
            if (test is null) continue;
            if (limit > 0 && passed + failed >= limit) break;

            string? error = RunTest(cpu, ram, test, info.FlagsMask);
            if (error is null) passed++;
            else
            {
                failed++;
                if (failures.Count < maxFailuresReported)
                    failures.Add($"#{test.Idx} {test.Name} [{string.Join(" ", test.Bytes.Select(b => b.ToString("X2")))}]\n{error}");
            }
        }

        return new FileResult(Path.GetFileName(file), info, passed, failed, failures);
    }

    /// <summary>Ejecuta un caso. Devuelve null si pasa o la descripción de las diferencias.</summary>
    static string? RunTest(Cpu cpu, TrackingRam ram, TestCase test, ushort flagsMask)
    {
        // Estado inicial
        foreach (uint a in ram.Written) ram.Data[a] = 0;
        ram.Written.Clear();
        foreach (var e in test.Initial.Ram) ram.Data[e[0]] = (byte)e[1];

        cpu.Reset();
        var r = test.Initial.Regs;
        cpu.AX = (ushort)r["ax"]; cpu.BX = (ushort)r["bx"]; cpu.CX = (ushort)r["cx"]; cpu.DX = (ushort)r["dx"];
        cpu.CS = (ushort)r["cs"]; cpu.SS = (ushort)r["ss"]; cpu.DS = (ushort)r["ds"]; cpu.ES = (ushort)r["es"];
        cpu.SP = (ushort)r["sp"]; cpu.BP = (ushort)r["bp"]; cpu.SI = (ushort)r["si"]; cpu.DI = (ushort)r["di"];
        cpu.IP = (ushort)r["ip"];
        cpu.Flags = (ushort)r["flags"];

        // Ejecutar la instrucción completa (todas las iteraciones si lleva REP)
        int guard = 0;
        do cpu.Step();
        while (cpu.RepeatPending && ++guard < 100_000);

        // Comparar registros
        var errors = new List<string>();
        foreach (string name in RegNames)
        {
            int expected = test.Final.Regs.TryGetValue(name, out int v) ? v : test.Initial.Regs[name];
            int actual = name switch
            {
                "ax" => cpu.AX, "bx" => cpu.BX, "cx" => cpu.CX, "dx" => cpu.DX,
                "cs" => cpu.CS, "ss" => cpu.SS, "ds" => cpu.DS, "es" => cpu.ES,
                "sp" => cpu.SP, "bp" => cpu.BP, "si" => cpu.SI, "di" => cpu.DI,
                "ip" => cpu.IP, _ => cpu.Flags,
            };
            if (name == "flags")
            {
                if ((expected & flagsMask) != (actual & flagsMask))
                    errors.Add($"  flags: esperado {expected:X4} ({FlagString(expected)}) obtenido {actual:X4} ({FlagString(actual)}) máscara {flagsMask:X4}");
            }
            else if (expected != actual)
            {
                errors.Add($"  {name}: esperado {expected:X4} obtenido {actual:X4}");
            }
        }

        // Comparar memoria: valores finales esperados y escrituras inesperadas
        var expectedRam = new Dictionary<uint, byte>();
        foreach (var e in test.Initial.Ram) expectedRam[(uint)e[0]] = (byte)e[1];
        foreach (var e in test.Final.Ram) expectedRam[(uint)e[0]] = (byte)e[1];

        // Si la instrucción terminó en el manejador de INT 0 (la IVT de los tests apunta a 0400h),
        // la copia de FLAGS apilada contiene los mismos bits indefinidos: se compara con la máscara.
        int Final(string reg) => test.Final.Regs.TryGetValue(reg, out int x) ? x : test.Initial.Regs[reg];
        uint frameFlags = uint.MaxValue;
        if (((Final("cs") << 4) + Final("ip")) == 0x400)
            frameFlags = (uint)(((Final("ss") << 4) + (ushort)(Final("sp") + 4)) & 0xFFFFF);

        foreach (var e in test.Final.Ram)
        {
            byte actual = ram.Data[e[0]];
            byte mask = 0xFF;
            if (e[0] == frameFlags) mask = (byte)flagsMask;
            else if (e[0] == ((frameFlags + 1) & 0xFFFFF)) mask = (byte)(flagsMask >> 8);
            if ((actual & mask) != (e[1] & mask)) errors.Add($"  ram[{e[0]:X5}]: esperado {e[1]:X2} obtenido {actual:X2}");
        }
        foreach (uint a in ram.Written.Distinct())
        {
            byte expected = expectedRam.TryGetValue(a, out byte b) ? b : (byte)0;
            if (ram.Data[a] != expected && !test.Final.Ram.Any(e => e[0] == a))
                errors.Add($"  ram[{a:X5}]: escritura inesperada {ram.Data[a]:X2} (esperado {expected:X2})");
        }

        return errors.Count == 0 ? null : string.Join("\n", errors);
    }

    static string FlagString(int f)
    {
        const string letters = "ODITSZAPC";
        var chars = new char[9];
        int[] allBits = [11, 10, 9, 8, 7, 6, 4, 2, 0];
        for (int i = 0; i < 9; i++) chars[i] = (f & (1 << allBits[i])) != 0 ? letters[i] : '-';
        return new string(chars);
    }
}
