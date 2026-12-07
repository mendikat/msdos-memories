using System.Collections.Concurrent;
using System.Diagnostics;
using Emu.Core.X86;
using Emu.CpuTest;

// Uso: Emu.CpuTest [--suite 8088|386] [--data <dir>] [--only 00,80.1,...] [--limit N] [--all] [--show N] [--verbose]
//   --suite    8088 (JSON, por defecto) o 386 (MOO, modo real)
//   --data     carpeta de los tests (por defecto testdata/8088/v2 o testdata/80386/v1_ex_real_mode)
//   --only     ejecuta solo esos ficheros (8088: 00, 80.1, F6.7; 386: nombre sin .MOO.gz, p. ej. 6601, 0FA4)
//   --limit    máximo de casos por fichero (0 = todos)
//   --all      incluye opcodes 'undefined' y 'fpu' (8088)
//   --show     fallos detallados por fichero (por defecto 2)
//   --verbose  muestra también los ficheros que pasan

string? dataDir = null;
string suite = "8088";
HashSet<string>? only = null;
int limit = 0, show = 2;
bool all = false, verbose = false;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--suite": suite = args[++i]; break;
        case "--data": dataDir = args[++i]; break;
        case "--only": only = new HashSet<string>(args[++i].Split(','), StringComparer.OrdinalIgnoreCase); break;
        case "--limit": limit = int.Parse(args[++i]); break;
        case "--show": show = int.Parse(args[++i]); break;
        case "--all": all = true; break;
        case "--verbose": verbose = true; break;
        default:
            Console.Error.WriteLine($"Argumento desconocido: {args[i]}");
            return 2;
    }
}

if (suite == "386") return Run386();

dataDir ??= FindDefaultDataDir();
if (dataDir is null || !File.Exists(Path.Combine(dataDir, "metadata.json")))
{
    Console.Error.WriteLine("No encuentro los tests. Descárgalos en testdata/8088/v2 o indica --data <dir>.");
    return 2;
}

var metadata = SingleStepSuite.LoadMetadata(Path.Combine(dataDir, "metadata.json"));
var runnable = new HashSet<string>(["normal", "alias", "undocumented"]);

var files = Directory.GetFiles(dataDir, "*.json.gz")
    .Select(f => (File: f, Key: SingleStepSuite.KeyOf(f)))
    .Where(x => only is null || only.Contains(x.Key))
    .Select(x => (x.File, x.Key, Info: metadata.GetValueOrDefault(x.Key)
                                        ?? metadata.GetValueOrDefault(x.Key.Split('.')[0])
                                        ?? new OpcodeInfo("normal", 0xFFFF)))
    .Where(x => all || runnable.Contains(x.Info.Status))
    .OrderBy(x => x.Key, StringComparer.Ordinal)
    .ToList();

Console.WriteLine($"Ejecutando {files.Count} ficheros de {dataDir}{(limit > 0 ? $" (máx. {limit} casos por fichero)" : "")}...");
var sw = Stopwatch.StartNew();
var results = new ConcurrentBag<FileResult>();

Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
    f => results.Add(SingleStepSuite.RunFile(f.File, f.Info, CpuModel.I8086, limit, show)));

return Report(results, sw);

int Report(IEnumerable<FileResult> all, Stopwatch sw)
{
    var list = all.OrderBy(r => r.File, StringComparer.Ordinal).ToList();
    int totalPassed = 0, totalFailed = 0;
    foreach (var r in list)
    {
        totalPassed += r.Passed;
        totalFailed += r.Failed;
        if (r.Failed == 0 && !verbose) continue;

        Console.WriteLine($"{(r.Failed == 0 ? "OK  " : "FAIL")} {r.File,-20} {r.Passed,6} ok {r.Failed,6} fallos");
        foreach (var f in r.Failures)
            Console.WriteLine("     " + f.Replace("\n", "\n     "));
    }

    int failedFiles = list.Count(r => r.Failed > 0);
    Console.WriteLine();
    Console.WriteLine($"Ficheros: {list.Count - failedFiles}/{list.Count} sin fallos");
    Console.WriteLine($"Casos:    {totalPassed} ok, {totalFailed} fallos ({100.0 * totalPassed / Math.Max(1, totalPassed + totalFailed):F3} %)");
    Console.WriteLine($"Tiempo:   {sw.Elapsed.TotalSeconds:F1} s");
    return totalFailed == 0 ? 0 : 1;
}

int Run386()
{
    string? dir = dataDir ?? FindDefaultDataDir(Path.Combine("80386", "v1_ex_real_mode"));
    if (dir is null || !Directory.Exists(dir))
    {
        Console.Error.WriteLine("No encuentro los tests del 386 (testdata/80386/v1_ex_real_mode) o indica --data <dir>.");
        return 2;
    }
    string root = Path.GetDirectoryName(Path.GetFullPath(dir))!;
    var masks = Suite386.LoadFlagMasks(Path.Combine(root, "80386.csv"));
    var revoked = File.ReadAllLines(Path.Combine(root, "revocation_list.txt"))
        .Where(l => !l.StartsWith('#')).Select(l => l.Trim().ToLowerInvariant()).ToHashSet();

    var files = Directory.GetFiles(dir, "*.MOO.gz")
        .Where(f => only is null || only.Contains(Path.GetFileName(f)[..Path.GetFileName(f).IndexOf(".MOO", StringComparison.OrdinalIgnoreCase)]))
        .OrderBy(f => f, StringComparer.Ordinal)
        .ToList();

    Console.WriteLine($"Ejecutando {files.Count} ficheros del 386 de {dir}{(limit > 0 ? $" (máx. {limit} casos por fichero)" : "")}...");
    var sw = Stopwatch.StartNew();
    var results = new ConcurrentBag<FileResult>();
    Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, f =>
    {
        string key = Suite386.OpcodeKey(f);
        uint mask = masks.GetValueOrDefault(key, masks.GetValueOrDefault(key.Split('.')[0], 0xFFFFFFFF));
        results.Add(Suite386.RunFile(f, mask, revoked, limit, show));
    });
    return Report(results, sw);
}

static string? FindDefaultDataDir(string relative = "8088/v2")
{
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
    {
        string candidate = Path.Combine(dir.FullName, "testdata", relative);
        if (Directory.Exists(candidate)) return candidate;
    }
    return null;
}
