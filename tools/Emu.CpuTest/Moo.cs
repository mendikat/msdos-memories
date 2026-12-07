using System.IO.Compression;
using System.Text;

namespace Emu.CpuTest;

/// <summary>Estado de registros de un test MOO (RG32): solo los presentes según la máscara.</summary>
public sealed class Moo32Regs
{
    public static readonly string[] Names =
        ["cr0", "cr3", "eax", "ebx", "ecx", "edx", "esi", "edi", "ebp", "esp", "cs", "ds", "es", "fs", "gs", "ss", "eip", "eflags", "dr6", "dr7"];

    public readonly uint?[] Values = new uint?[Names.Length];

    public uint? this[string name] => Values[Array.IndexOf(Names, name)];
}

public sealed class MooTest
{
    public int Index;
    public string Name = "";
    public byte[] Bytes = [];
    public Moo32Regs InitialRegs = new();
    public Moo32Regs FinalRegs = new();
    public Moo32Regs? FinalMasks;
    public List<(uint Address, byte Value)> InitialRam = [];
    public List<(uint Address, byte Value)> FinalRam = [];
    public int? ExceptionNumber;
    public uint ExceptionFlagAddress;
    public string Hash = "";
}

/// <summary>Lector del formato binario MOO (SingleStepTests 286/386), versión 1.1.</summary>
public static class MooReader
{
    public static (Moo32Regs? FileMasks, List<MooTest> Tests) Read(string path)
    {
        using var stream = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
            ? (Stream)new GZipStream(File.OpenRead(path), CompressionMode.Decompress)
            : File.OpenRead(path);
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        var data = ms.ToArray();

        Moo32Regs? fileMasks = null;
        var tests = new List<MooTest>();
        int p = 0;
        while (p + 8 <= data.Length)
        {
            string id = Encoding.ASCII.GetString(data, p, 4);
            int length = BitConverter.ToInt32(data, p + 4);
            int body = p + 8;
            switch (id)
            {
                case "RM32": fileMasks = ReadRegs32(data, body); break;
                case "TEST": tests.Add(ReadTest(data, body, length)); break;
            }
            p = body + length;
        }
        return (fileMasks, tests);
    }

    static MooTest ReadTest(byte[] d, int start, int length)
    {
        var test = new MooTest { Index = BitConverter.ToInt32(d, start) };
        int p = start + 4, end = start + length;
        while (p + 8 <= end)
        {
            string id = Encoding.ASCII.GetString(d, p, 4);
            int len = BitConverter.ToInt32(d, p + 4);
            int body = p + 8;
            switch (id)
            {
                case "NAME": test.Name = Encoding.ASCII.GetString(d, body + 4, BitConverter.ToInt32(d, body)); break;
                case "BYTS": test.Bytes = d.AsSpan(body + 4, BitConverter.ToInt32(d, body)).ToArray(); break;
                case "INIT": ReadState(d, body, len, test, initial: true); break;
                case "FINA": ReadState(d, body, len, test, initial: false); break;
                case "EXCP":
                    test.ExceptionNumber = d[body];
                    test.ExceptionFlagAddress = BitConverter.ToUInt32(d, body + 1);
                    break;
                case "HASH": test.Hash = Convert.ToHexString(d, body, 20).ToLowerInvariant(); break;
            }
            p = body + len;
        }
        return test;
    }

    static void ReadState(byte[] d, int start, int length, MooTest test, bool initial)
    {
        int p = start, end = start + length;
        while (p + 8 <= end)
        {
            string id = Encoding.ASCII.GetString(d, p, 4);
            int len = BitConverter.ToInt32(d, p + 4);
            int body = p + 8;
            switch (id)
            {
                case "RG32":
                    if (initial) test.InitialRegs = ReadRegs32(d, body);
                    else test.FinalRegs = ReadRegs32(d, body);
                    break;
                case "RM32":
                    if (!initial) test.FinalMasks = ReadRegs32(d, body);
                    break;
                case "RAM ":
                {
                    int count = BitConverter.ToInt32(d, body);
                    var list = initial ? test.InitialRam : test.FinalRam;
                    for (int i = 0; i < count; i++)
                        list.Add((BitConverter.ToUInt32(d, body + 4 + i * 5), d[body + 8 + i * 5]));
                    break;
                }
            }
            p = body + len;
        }
    }

    static Moo32Regs ReadRegs32(byte[] d, int p)
    {
        var regs = new Moo32Regs();
        uint mask = BitConverter.ToUInt32(d, p);
        p += 4;
        for (int i = 0; i < Moo32Regs.Names.Length; i++)
        {
            if ((mask & (1u << i)) == 0) continue;
            regs.Values[i] = BitConverter.ToUInt32(d, p);
            p += 4;
        }
        return regs;
    }
}
