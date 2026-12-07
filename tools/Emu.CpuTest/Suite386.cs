using Emu.Core.Bus;
using Emu.Core.X86;

namespace Emu.CpuTest;

/// <summary>RAM de 16 MB que registra las escrituras (para detectar escrituras indebidas).</summary>
sealed class TrackingRam16M : IMemoryDevice
{
    public const int Size = 16 * 1024 * 1024;
    public readonly byte[] Data = new byte[Size];
    public readonly List<uint> Written = new();

    public byte Read(uint address) => address < Size ? Data[address] : (byte)0xFF;

    public void Write(uint address, byte value)
    {
        if (address >= Size) return;
        Data[address] = value;
        Written.Add(address);
    }
}

/// <summary>Ejecuta la suite SingleStepTests 80386 (modo real, formato MOO).</summary>
public static class Suite386
{
    /// <summary>Máscaras de flags indefinidos de 80386.csv por opcode ("01", "0FBC", "D3.4").</summary>
    public static Dictionary<string, uint> LoadFlagMasks(string csvPath)
    {
        var result = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        var lines = File.ReadAllLines(csvPath);
        var header = lines[0].Split(',');
        int opIdx = Array.IndexOf(header, "op"), exIdx = Array.IndexOf(header, "ex"), maskIdx = Array.IndexOf(header, "f_umask");
        foreach (var line in lines.Skip(1))
        {
            var f = line.Split(',');
            if (f.Length <= maskIdx || string.IsNullOrEmpty(f[maskIdx])) continue;
            string key = string.IsNullOrEmpty(f[exIdx]) ? f[opIdx] : $"{f[opIdx]}.{f[exIdx]}";
            result[key] = Convert.ToUInt32(f[maskIdx], 16) | 0xFFFF0000;
        }
        return result;
    }

    /// <summary>Clave del CSV a partir del fichero: "6766D3.4.MOO.gz" → "D3.4".</summary>
    public static string OpcodeKey(string file)
    {
        string name = Path.GetFileName(file);
        name = name[..name.IndexOf(".MOO", StringComparison.OrdinalIgnoreCase)];
        while (name.Length > 2 && (name.StartsWith("66") || name.StartsWith("67"))) name = name[2..];
        return name;
    }

    public static FileResult RunFile(string file, uint flagsMask, HashSet<string> revoked, int limit, int maxFailures)
    {
        var ram = new TrackingRam16M();
        var memory = new MemoryBus(0, addressBits: 32);
        memory.Map(0, TrackingRam16M.Size, ram);
        var cpu = new Cpu(CpuModel.I80386, memory, new IoBus());

        var (fileMasks, tests) = MooReader.Read(file);
        int passed = 0, failed = 0;
        var failures = new List<string>();

        foreach (var test in tests)
        {
            if (revoked.Contains(test.Hash)) continue;
            if (limit > 0 && passed + failed >= limit) break;
            string? error;
            try
            {
                error = Run(cpu, ram, test, fileMasks, flagsMask);
            }
            catch (Exception ex)
            {
                error = $"  excepción del emulador: {ex.GetType().Name}: {ex.Message}";
            }
            if (error is null) passed++;
            else
            {
                failed++;
                if (failures.Count < maxFailures)
                {
                    var init = test.InitialRegs;
                    string regs = string.Join(" ", new[] { "eax", "ebx", "ecx", "edx", "esi", "edi", "ebp", "esp", "cs", "eip", "ss", "ds", "es", "eflags" }
                        .Select(n => $"{n}={init[n]:X}"));
                    failures.Add($"#{test.Index} {test.Name} [{string.Join(" ", test.Bytes.Select(b => b.ToString("X2")))}]"
                                 + (test.ExceptionNumber is { } x ? $" exc={x}" : "") + $"\n  inicial: {regs}\n{error}");
                }
            }
        }
        return new FileResult(Path.GetFileName(file), new OpcodeInfo("normal", (ushort)flagsMask), passed, failed, failures);
    }

    static string? Run(Cpu cpu, TrackingRam16M ram, MooTest test, Moo32Regs? fileMasks, uint flagsMask)
    {
        foreach (uint a in ram.Written) ram.Data[a] = 0;
        ram.Written.Clear();
        foreach (var (a, v) in test.InitialRam) ram.Data[a] = v;

        cpu.Reset();
        var r = test.InitialRegs;
        cpu.Cr0 = r["cr0"]!.Value & 0x10; // modo real (PE=0, PG=0); se conserva ET
        cpu.Cr3 = r["cr3"]!.Value;
        cpu.EAX = r["eax"]!.Value; cpu.EBX = r["ebx"]!.Value; cpu.ECX = r["ecx"]!.Value; cpu.EDX = r["edx"]!.Value;
        cpu.ESI = r["esi"]!.Value; cpu.EDI = r["edi"]!.Value; cpu.EBP = r["ebp"]!.Value; cpu.ESP = r["esp"]!.Value;
        cpu.CS = (ushort)r["cs"]!.Value; cpu.DS = (ushort)r["ds"]!.Value; cpu.ES = (ushort)r["es"]!.Value;
        cpu.FS = (ushort)r["fs"]!.Value; cpu.GS = (ushort)r["gs"]!.Value; cpu.SS = (ushort)r["ss"]!.Value;
        cpu.EIP = r["eip"]!.Value;
        cpu.EFlags = r["eflags"]!.Value;
        cpu.Dr[6] = r["dr6"]!.Value;
        cpu.Dr[7] = r["dr7"]!.Value;

        // Hasta el HLT final (la instrucción probada va seguida de F4)
        for (int i = 0; i < 200_000 && !cpu.Halted; i++) cpu.Step();
        if (!cpu.Halted) return "  no llegó al HLT";

        var errors = new List<string>();
        string[] compared = ["eax", "ebx", "ecx", "edx", "esi", "edi", "ebp", "esp", "cs", "ds", "es", "fs", "gs", "ss", "eip", "eflags"];
        foreach (string name in compared)
        {
            int idx = Array.IndexOf(Moo32Regs.Names, name);
            uint expected = test.FinalRegs.Values[idx] ?? test.InitialRegs.Values[idx]!.Value;
            uint actual = name switch
            {
                "eax" => cpu.EAX, "ebx" => cpu.EBX, "ecx" => cpu.ECX, "edx" => cpu.EDX,
                "esi" => cpu.ESI, "edi" => cpu.EDI, "ebp" => cpu.EBP, "esp" => cpu.ESP,
                "cs" => cpu.CS, "ds" => cpu.DS, "es" => cpu.ES, "fs" => cpu.FS, "gs" => cpu.GS, "ss" => cpu.SS,
                "eip" => cpu.EIP, _ => cpu.EFlags,
            };
            uint mask = 0xFFFFFFFF;
            if (name is "cs" or "ds" or "es" or "fs" or "gs" or "ss") mask = 0xFFFF;
            if (name == "eflags") mask = 0x00037FD7 & flagsMask;
            if (fileMasks?.Values[idx] is { } fm) mask &= fm;
            if (test.FinalMasks?.Values[idx] is { } tm) mask &= tm;
            if ((expected & mask) != (actual & mask))
                errors.Add($"  {name}: esperado {expected:X8} obtenido {actual:X8}" + (name == "eflags" ? $" (máscara {mask:X8})" : ""));
        }

        uint flagLo = test.ExceptionNumber is not null ? test.ExceptionFlagAddress : uint.MaxValue;
        var expectedRam = new Dictionary<uint, byte>();
        foreach (var (a, v) in test.InitialRam) expectedRam[a] = v;
        foreach (var (a, v) in test.FinalRam) expectedRam[a] = v;
        foreach (var (a, v) in test.FinalRam)
        {
            byte mask = 0xFF;
            if (a == flagLo) mask = (byte)flagsMask;
            else if (a == flagLo + 1) mask = (byte)(flagsMask >> 8);
            if ((ram.Data[a] & mask) != (v & mask)) errors.Add($"  ram[{a:X6}]: esperado {v:X2} obtenido {ram.Data[a]:X2}");
        }
        foreach (uint a in ram.Written.Distinct())
        {
            byte expected = expectedRam.TryGetValue(a, out byte b) ? b : (byte)0;
            if (ram.Data[a] != expected && !test.FinalRam.Any(e => e.Address == a))
                errors.Add($"  ram[{a:X6}]: escritura inesperada {ram.Data[a]:X2} (esperado {expected:X2})");
        }

        return errors.Count == 0 ? null : string.Join("\n", errors);
    }
}
