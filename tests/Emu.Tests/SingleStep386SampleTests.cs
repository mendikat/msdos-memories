using Emu.CpuTest;

namespace Emu.Tests;

/// <summary>
/// Muestra de la suite SingleStepTests 80386 (modo real): los primeros casos de cada fichero.
/// La suite completa se ejecuta con <c>tools/Emu.CpuTest --suite 386</c>. Sin testdata/ no hace nada.
/// </summary>
public class SingleStep386SampleTests
{
    const int CasesPerFile = 25;

    [Fact]
    public void FirstCasesOfEveryOpcode()
    {
        string dir = Path.Combine(ConfigTests.FindRepoRoot(), "testdata", "80386", "v1_ex_real_mode");
        if (!Directory.Exists(dir)) return;

        string root = Path.GetDirectoryName(dir)!;
        var masks = Suite386.LoadFlagMasks(Path.Combine(root, "80386.csv"));
        var revoked = File.ReadAllLines(Path.Combine(root, "revocation_list.txt"))
            .Where(l => !l.StartsWith('#')).Select(l => l.Trim().ToLowerInvariant()).ToHashSet();

        var failures = new List<string>();
        Parallel.ForEach(Directory.GetFiles(dir, "*.MOO.gz"), file =>
        {
            string key = Suite386.OpcodeKey(file);
            uint mask = masks.GetValueOrDefault(key, masks.GetValueOrDefault(key.Split('.')[0], 0xFFFFFFFF));
            var result = Suite386.RunFile(file, mask, revoked, CasesPerFile, 1);
            if (result.Failed > 0)
                lock (failures) failures.Add($"{result.File}: {result.Failed} fallos\n{string.Join("\n", result.Failures)}");
        });

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }
}
