using Emu.Core.X86;
using Emu.CpuTest;

namespace Emu.Tests;

/// <summary>
/// Muestra rápida de la suite SingleStepTests 8088 (los primeros casos de cada opcode).
/// La suite completa se ejecuta con tools/Emu.CpuTest. Si testdata/ no está descargado, no hace nada.
/// </summary>
public class SingleStepSampleTests
{
    const int CasesPerFile = 100;

    public static TheoryData<string> Files()
    {
        var data = new TheoryData<string>();
        string dir = DataDir();
        if (!Directory.Exists(dir))
        {
            data.Add("(sin datos)");
            return data;
        }

        var metadata = SingleStepSuite.LoadMetadata(Path.Combine(dir, "metadata.json"));
        foreach (string file in Directory.GetFiles(dir, "*.json.gz").Order(StringComparer.Ordinal))
        {
            string key = SingleStepSuite.KeyOf(file);
            var info = metadata.GetValueOrDefault(key) ?? metadata.GetValueOrDefault(key.Split('.')[0]);
            if (info?.Status is "normal" or "alias" or "undocumented") data.Add(key);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void Opcode(string key)
    {
        if (key == "(sin datos)") return;

        string dir = DataDir();
        var metadata = SingleStepSuite.LoadMetadata(Path.Combine(dir, "metadata.json"));
        var info = metadata.GetValueOrDefault(key) ?? metadata[key.Split('.')[0]];
        var result = SingleStepSuite.RunFile(Path.Combine(dir, key + ".json.gz"), info, CpuModel.I8086, CasesPerFile, 3);

        Assert.True(result.Failed == 0, $"{result.Failed} fallos:\n{string.Join("\n", result.Failures)}");
    }

    static string DataDir() => Path.Combine(ConfigTests.FindRepoRoot(), "testdata", "8088", "v2");
}
