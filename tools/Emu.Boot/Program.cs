using System.Diagnostics;
using Emu.Core.X86;
using Emu.Machine;
using Emu.Machine.Input;
using Emu.Machine.Video;
using Emu.Storage;

// Arranca una imagen sin interfaz y muestra la pantalla de texto.
// Uso: Emu.Boot <imagen-hd> [segundos-emulados=20] [--floppy <img> (si es arrancable, arranca desde A:)] [--cpu 8086|80186|286|386]
//      [--type "texto"]    teclea el texto (como scancodes) tras el arranque y espera 3 s más
//      [--config "texto"]  sustituye CONFIG.SYS (solo en memoria; la imagen no se modifica). \n = salto de línea
//      [--autoexec "texto"] sustituye AUTOEXEC.BAT igual que --config
//      [--mount P=C:\carpeta[,ro]]  monta una carpeta del anfitrión como unidad (se puede repetir)
if (args.Length == 0)
{
    Console.WriteLine("Uso: Emu.Boot <imagen-hd> [segundos] [--floppy img] [--cpu 386] [--type texto] [--config texto] [--autoexec texto] [--mount P=carpeta]");
    return 2;
}

string? hd = args[0] == "-" ? null : args[0];
double seconds = 20;
double cycles = 20_000;
int memMb = 16;
string? floppy = null, type = null, config = null, autoexec = null, fourDos = null;
var cpu = CpuModel.I80186;
var video = Emu.Core.VideoAdapter.Svga;
var sbModel = Emu.Core.SoundBlasterModel.Sb2;
var mounts = new List<Emu.HostFs.HostDrive>();
var copyDirs = new List<string>();
string? installWindows = null, stageWindows = null;
string? traceIo = null;
for (int i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--floppy": floppy = args[++i]; break;
        case "--cpu": cpu = args[++i] switch { "8086" => CpuModel.I8086, "286" => CpuModel.I80286, "386" => CpuModel.I80386, "486" => CpuModel.I80486, _ => CpuModel.I80186 }; break;
        case "--type": type = args[++i]; break;
        case "--video": video = Enum.Parse<Emu.Core.VideoAdapter>(args[++i], ignoreCase: true); break;
        case "--sb": sbModel = Enum.Parse<Emu.Core.SoundBlasterModel>(args[++i], ignoreCase: true); break;
        case "--config": config = args[++i]; break;
        case "--autoexec": autoexec = args[++i]; break;
        case "--mount":
        {
            string spec = args[++i];
            bool ro = spec.EndsWith(",ro", StringComparison.OrdinalIgnoreCase);
            if (ro) spec = spec[..^3];
            mounts.Add(new Emu.HostFs.HostDrive(spec[0], spec[2..], ro));
            break;
        }
        case "--cd": // --cd R:imagen.iso
        {
            string spec = args[++i];
            mounts.Add(Emu.HostFs.HostDrive.CdRom(spec[0], Emu.HostFs.Iso9660Image.Open(spec[2..])));
            break;
        }
        case "--keep": break;
        case "--overlay-dir": i++; break;
        case "--cat": i++; break; // --cat \RUTA: muestra un fichero del disco C: y sale
        case "--copy-dir": copyDirs.Add(args[++i]); break;
        case "--stage-windows": stageWindows = args[++i]; break;
        case "--install-windows": installWindows = args[++i]; break; // como el menú de la aplicación
        case "--trace-io": traceIo = args[++i]; break; // --trace-io 3B0-3DF: accesos a esos puertos por la salida de error // --copy-dir CARPETA=\DESTINO: copia recursiva (en memoria salvo --keep)
        case "--4dos": fourDos = args[++i]; break;
        case "--mem": memMb = int.Parse(args[++i]); break;
        case "--cycles": cycles = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
        case "--script": i++; break;
        case "--create-hd":
        {
            int mb = int.Parse(args[++i]);
            if (hd != null && !File.Exists(hd)) Console.WriteLine($"Disco nuevo: {DiskMaintenance.CreateBlankHardDisk(hd, mb)}");
            break;
        }
        default: seconds = double.Parse(args[i], System.Globalization.CultureInfo.InvariantCulture); break;
    }
}

// Con --keep las escrituras van a la imagen (para instalaciones de prueba en discos nuevos)
bool keep = args.Contains("--keep");
// --overlay-dir CARPETA: usa el fichero de cambios (overlay) que haya en esa carpeta, como la aplicación; los cambios van ahí
string? overlayDir = Array.IndexOf(args, "--overlay-dir") is int od and >= 0 ? args[od + 1] : null;
var hdDev = hd is null ? null : overlayDir != null ? DiskImage.Open(hd, DiskWriteMode.Overlay, overlayDir) : DiskImage.Open(hd, keep ? DiskWriteMode.WriteThrough : DiskWriteMode.Discard);
if (Array.IndexOf(args, "--cat") is int catAt and >= 0 && hdDev != null)
{
    var data = Emu.Storage.Fat.FatVolume.Open(hdDev)?.ReadFile(args[catAt + 1]);
    Console.WriteLine(data is null ? $"No existe {args[catAt + 1]}" : System.Text.Encoding.Latin1.GetString(data));
    return 0;
}
var fdDev = floppy is null ? null : DiskImage.Open(floppy, DiskWriteMode.Discard);
void Replace(string file, string? content)
{
    if (content is null || hdDev is null) return;
    var text = content.Replace("\\n", "\n").Replace("\r\n", "\n").Replace("\n", "\r\n");
    if (!(Emu.Storage.Fat.FatVolume.Open(hdDev)?.OverwriteFile(file, System.Text.Encoding.ASCII.GetBytes(text)) ?? false))
        Console.WriteLine($"No se pudo sustituir {file}.");
}
foreach (string spec in copyDirs)
{
    int eq = spec.IndexOf('=');
    if (hdDev is null || eq < 0 || Emu.Storage.Fat.FatVolume.Open(hdDev) is not { } volume) break;
    Console.WriteLine($"Copiados {CopyTree(volume, spec[..eq], spec[(eq + 1)..])} ficheros a {spec[(eq + 1)..]}");
}
static int CopyTree(Emu.Storage.Fat.FatVolume volume, string source, string dest)
{
    if (!volume.CreateDirectory(dest)) throw new InvalidOperationException($"No se pudo crear {dest}");
    int n = 0;
    foreach (string f in Directory.GetFiles(source))
    {
        if (!volume.WriteFile($@"{dest}\{Path.GetFileName(f)}", File.ReadAllBytes(f))) throw new InvalidOperationException($"No se pudo copiar {f}");
        n++;
    }
    foreach (string d in Directory.GetDirectories(source)) n += CopyTree(volume, d, $@"{dest}\{Path.GetFileName(d)}");
    return n;
}
Replace(@"\CONFIG.SYS", config);
Replace(@"\AUTOEXEC.BAT", autoexec);
if (stageWindows != null && hdDev != null) // como «Instalar Windows 3.x desde disquetes» de la aplicación
{
    var s = Emu.Machine.Dos.WindowsInstaller.StageSetup(hdDev, Emu.Storage.InstallSourceReader.Read([stageWindows]));
    Console.WriteLine($"Instalación de Windows: {s.Files} ficheros; ejecutar {s.Command}; {s.ConfigChange}");
}
if (installWindows != null && hdDev != null)
{
    var r = Emu.Machine.Dos.WindowsInstaller.Install(hdDev, installWindows);
    Console.WriteLine($"Windows: {r.Copied} ficheros; {string.Join("; ", r.Changes)}");
}
if (mounts.Count > 0 && hdDev != null)
{
    string? change = Emu.Machine.Dos.ConfigSysPatcher.EnsureLastDrive(hdDev, mounts.Max(m => m.Letter));
    if (change != null) Console.WriteLine($"CONFIG.SYS: {change}");
}
if (fourDos != null && hdDev != null) Console.WriteLine(Emu.Machine.Dos.FourDosInstaller.Apply(hdDev, fourDos, true));
var fonts = FontSet.Load(new[] { hdDev, fdDev }.OfType<IBlockDevice>(), cacheDir: null);
using var machine = new PcMachine(new MachineOptions
{
    Cpu = cpu, CyclesPerMs = cycles, MemoryMB = memMb, HardDisk = hdDev, FloppyA = fdDev, Fonts = fonts, HostDrives = mounts, Video = video, BlasterModel = sbModel,
});

if (traceIo is { } range)
{
    // Solo en modo protegido o V86 (para depurar controladores como los VxD de Windows)
    ushort lo = Convert.ToUInt16(range.Split('-')[0], 16), hi = Convert.ToUInt16(range.Split('-')[^1], 16);
    var c = machine.Cpu;
    machine.Io.Trace = (port, value, write) =>
    {
        if (port < lo || port > hi || !c.ProtectedMode) return;
        Console.Error.WriteLine($"[io] {(c.Virtual8086 ? "V86" : "PM ")} {c.CS:X4}:{c.EIP:X8} {(write ? "OUT" : "IN ")} {port:X3} {value:X2}");
    };
    // Accesos a A0000h-BFFFFh desde modo protegido mientras GC6 no es el del modo de texto (0Eh)
    machine.Memory.Map(0xA0000, 0x28000, new TracingVideoMemory(machine));
    machine.Memory.Map(0x0000, 0x1000, new TracingLowMemory(machine));
}
List<float>? recording = null;
string? recordPath = null;
var sw = Stopwatch.StartNew();
Run(seconds);
if (type != null)
{
    machine.Keyboard.EnqueueFromHost(UsKeyboard.ForText(type));
    Run(3);
}

// --script fichero: una orden por línea
//   wait N            ejecuta N segundos emulados
//   until TEXTO [N]   ejecuta hasta que TEXTO aparezca en pantalla (máx. N s, por defecto 120)
//   type TEXTO        teclea (\n = Intro)
//   key enter|esc|f3|f8|y|n   pulsa una tecla
//   insert RUTA / eject       cambia el disquete de A:
//   screen            muestra la pantalla
//   bench N / where N  MIPS en N s emulados / N muestras (cada 10 ms) de dónde está la CPU
(double X, double Y) mousePos = (0.5, 0.5);
int scriptIndex = Array.IndexOf(args, "--script");
if (scriptIndex > 0)
{
    foreach (string raw in File.ReadAllLines(args[scriptIndex + 1]))
    {
        string line = raw.Trim();
        if (line.Length == 0 || line.StartsWith('#')) continue;
        int space = line.IndexOf(' ');
        string cmd = space < 0 ? line : line[..space], arg = space < 0 ? "" : line[(space + 1)..];
        switch (cmd)
        {
            case "wait": Run(double.Parse(arg, System.Globalization.CultureInfo.InvariantCulture)); break;
            case "bench": // bench N: N segundos emulados lo más rápido posible; informa de MIPS y % de tiempo real
            {
                double s = double.Parse(arg, System.Globalization.CultureInfo.InvariantCulture);
                long i0 = machine.Cpu.InstructionCount, w0 = machine.Vga.CpuWrites;
                var bw = Stopwatch.StartNew();
                Run(s);
                double real = bw.Elapsed.TotalSeconds;
                Console.WriteLine($"[bench] {s} s emulados en {real:F2} s reales: {(machine.Cpu.InstructionCount - i0) / real / 1e6:F1} MIPS, " +
                                  $"{s * 100 / real:F0} % de tiempo real; {(machine.Vga.CpuWrites - w0) / s / 1024:F0} KB/s escritos en vídeo");
                break;
            }
            case "until":
            {
                var parts = arg.Split('|');
                double max = parts.Length > 1 ? double.Parse(parts[1]) : 120;
                bool found = false;
                for (int s = 0; s < max && !found; s++)
                {
                    Run(1);
                    found = string.Join("\n", ScreenRenderer.GetTextLines(machine)).Contains(parts[0], StringComparison.OrdinalIgnoreCase);
                }
                Console.WriteLine(found ? $"[guion] visto «{parts[0]}» a los {machine.Scheduler.NowMs / 1000:F0} s" : $"[guion] NO apareció «{parts[0]}»");
                if (!found) { PrintScreen(); return 1; }
                break;
            }
            case "type":
                foreach (char c in arg.Replace("\\n", "\n"))
                {
                    machine.Keyboard.EnqueueFromHost(UsKeyboard.ForChar(c));
                    Run(0.15);
                }
                break;
            case "biostype": // como el menú Aplicaciones: directo al búfer de la BIOS, sin pasar por KEYB
                machine.Bios.TypeText(arg.Replace("\\n", "\r").Replace("\\e", "\x1B"));
                Run(0.5);
                break;
            case "key":
                machine.Keyboard.EnqueueFromHost(arg switch
                {
                    "f1" => [0x3B, 0xBB], "shiftf1" => [0x2A, 0x3B, 0xBB, 0xAA],
                    "enter" => [0x1C, 0x9C], "f6" => [0x40, 0xC0], "esc" => [0x01, 0x81], "f3" => [0x3D, 0xBD], "f8" => [0x42, 0xC2],
                    "y" => [0x15, 0x95], "n" => [0x31, 0xB1], "up" => [0xE0, 0x48, 0xE0, 0xC8], "down" => [0xE0, 0x50, 0xE0, 0xD0],
                    "space" => [0x39, 0xB9], "tab" => [0x0F, 0x8F], "left" => [0xE0, 0x4B, 0xE0, 0xCB], "right" => [0xE0, 0x4D, 0xE0, 0xCD],
                    _ => throw new ArgumentException($"Tecla desconocida: {arg}"),
                });
                Run(0.5);
                break;
            case "insert": machine.InsertFloppy(DiskImage.Open(arg, DiskWriteMode.Discard)); Console.WriteLine($"[guion] disquete: {Path.GetFileName(arg)}"); break;
            case "eject": machine.InsertFloppy(null); Console.WriteLine("[guion] disquete expulsado"); break;
            case "screen": PrintScreen(); break;
            case "ring": machine.Cpu.DumpTrace(); break; // vuelca el anillo de EMU_TRACE_RING
            case "mouse": // mouse X Y: lleva el ratón del anfitrión a esa posición (fracción 0-1 de la pantalla) en 10 pasos
            {
                var parts = arg.Split(' ');
                double x = double.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture);
                double y = double.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
                var (x0, y0) = mousePos;
                for (int k = 1; k <= 10; k++)
                {
                    machine.HostMouse.MoveTo(x0 + (x - x0) * k / 10, y0 + (y - y0) * k / 10);
                    Run(0.02);
                }
                mousePos = (x, y);
                break;
            }
            case "click": // click: botón izquierdo
                machine.HostMouse.SetButton(Emu.Machine.Input.HostMouse.Left, true);
                Run(0.1);
                machine.HostMouse.SetButton(Emu.Machine.Input.HostMouse.Left, false);
                Run(0.3);
                break;
            case "lin": // lin DIRECCIÓN N: N bytes de memoria lineal (a través de la paginación activa)
            {
                var parts = arg.Split(' ');
                uint address = Convert.ToUInt32(parts[0], 16);
                int count = parts.Length > 1 ? Convert.ToInt32(parts[1], 16) : 0x100;
                for (int row = 0; row < count; row += 16)
                    Console.WriteLine($"[lin] {address + row:X8} " + string.Join(" ", Enumerable.Range(0, Math.Min(16, count - row)).Select(k => machine.Cpu.PeekLinear((uint)(address + row + k)).ToString("X2"))));
                break;
            }
            case "watch": // watch DIRECCIÓN [S]: avanza de 1 ms en 1 ms hasta que cambie la palabra en esa dirección física
            {
                var parts = arg.Split(' ');
                uint address = Convert.ToUInt32(parts[0], 16);
                double max = parts.Length > 1 ? double.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) : 30;
                ushort before = machine.Memory.Read16(address);
                // Con EMU_WATCH_FROM=s (segundos emulados) avanza de instrucción en instrucción a partir de ese momento
                double fineFrom = double.TryParse(Environment.GetEnvironmentVariable("EMU_WATCH_FROM"), System.Globalization.CultureInfo.InvariantCulture, out double f) ? f : double.MaxValue;
                for (double t = 0; t < max; t += 0.001)
                {
                    if (machine.Scheduler.NowMs / 1000 >= fineFrom)
                    {
                        long end = machine.Scheduler.Now + machine.Scheduler.MsToTicks(1);
                        while (machine.Scheduler.Now < end && machine.Memory.Read16(address) == before) machine.Run(1);
                    }
                    else Run(0.001);
                    ushort now = machine.Memory.Read16(address);
                    if (now == before) continue;
                    Console.WriteLine($"[watch] {address:X}: {before:X4} → {now:X4} a los {machine.Scheduler.NowMs / 1000:F3} s; CS:IP={machine.Cpu.CS:X4}:{machine.Cpu.EIP:X4}");
                    machine.Cpu.DumpTrace();
                    before = now;
                    break;
                }
                break;
            }
            case "where": // where N: N muestras cada 10 ms de dónde está la CPU (CS:EIP y modo)
            {
                var hist = new Dictionary<string, int>();
                for (int k = 0; k < int.Parse(arg); k++)
                {
                    Run(0.01);
                    var c = machine.Cpu;
                    string key = $"{(c.Virtual8086 ? "V86" : c.ProtectedMode ? "PM " : "RM ")} {c.CS:X4}:{c.EIP:X4}";
                    hist[key] = hist.GetValueOrDefault(key) + 1;
                }
                foreach (var (k, n) in hist.OrderByDescending(h => h.Value).Take(40)) Console.WriteLine($"[where] {n,4} {k}");
                break;
            }
            case "png": // png FICHERO.png: imagen tal como la dibuja el renderizador, y los registros que la definen
            {
                var renderer = new ScreenRenderer();
                renderer.Render(machine, true, true);
                WritePng(arg, renderer.Pixels, renderer.Width, renderer.Height);
                var v = machine.Vga;
                Console.WriteLine($"[guion] {renderer.Width}×{renderer.Height} → {arg}; modo BIOS {machine.Memory.Read8(0x449):X2}h, " +
                    $"CRTC {string.Join(" ", v.Crtc.Take(0x19).Select(b => b.ToString("X2")))}; SEQ {string.Join(" ", v.Sequencer.Take(5).Select(b => b.ToString("X2")))}; " +
                    $"GC {string.Join(" ", v.Graphics.Take(9).Select(b => b.ToString("X2")))}; ATTR10-14 {string.Join(" ", v.Attribute.Skip(0x10).Take(5).Select(b => b.ToString("X2")))}; MISC {v.MiscOutput:X2}");
                break;
            }
            case "record": // record FICHERO.wav: guarda la salida del mezclador (sin tiempo real) hasta "stoprecord"
                recordPath = arg;
                machine.Mixer.Sync();
                machine.Mixer.Output.Clear();
                recording = [];
                break;
            case "stoprecord":
                DrainRecording();
                WriteWav(recordPath!, recording!.ToArray(), 1f);
                Console.WriteLine($"[guion] grabados {recording.Count / 44100.0:F1} s en {recordPath}; {SignalReport(recording.ToArray())}");
                recording = null;
                break;
            case "realtime": // realtime SEGUNDOS FICHERO.wav: como la aplicación, en tiempo real, con un consumidor a 44,1 kHz
            {
                var parts = arg.Split(' ', 2);
                RealTime(double.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture), parts[1]);
                break;
            }
            default: throw new ArgumentException($"Orden desconocida en el guion: {line}");
        }
    }
}
sw.Stop();

void PrintScreen()
{
    Console.WriteLine(new string('=', 80));
    foreach (var l in ScreenRenderer.GetTextLines(machine)) if (l.Length > 0) Console.WriteLine(l);
    Console.WriteLine(new string('=', 80));
}

Console.WriteLine($"Fuente: {fonts.Source}");
Console.WriteLine($"{machine.Cpu.InstructionCount:N0} instrucciones, {machine.Scheduler.NowMs / 1000:F1} s emulados en {sw.Elapsed.TotalSeconds:F1} s reales; CS:IP={machine.Cpu.CS:X4}:{machine.Cpu.IP:X4}");
var faults = machine.Cpu.FaultCounts.Select((n, v) => (n, v)).Where(x => x.n > 0).Select(x => $"#{x.v}×{x.n}");
Console.WriteLine($"Modo: {(machine.Cpu.Virtual8086 ? "V86" : machine.Cpu.ProtectedMode ? "protegido" : "real")}, paginación {(machine.Cpu.PagingEnabled ? "sí" : "no")}; fallos: {string.Join(" ", faults)}");
var dos = Emu.Machine.Dos.DosStructures.Find(machine.Cpu.PeekLinear);
Console.WriteLine(dos is null ? "DOS: no encontrado" : "DOS: " + dos.Describe());
Console.WriteLine($"INT 2Fh → {machine.Memory.Read16(0x2F * 4 + 2):X4}:{machine.Memory.Read16(0x2F * 4):X4}; redirector instalado: {machine.Redirector?.Installed}");
if (Environment.GetEnvironmentVariable("EMU_DUMP_2F") == "1")
{
    uint h = Environment.GetEnvironmentVariable("EMU_DUMP_AT") is { } at ? Convert.ToUInt32(at, 16) : ((uint)machine.Memory.Read16(0x2F * 4 + 2) << 4) + machine.Memory.Read16(0x2F * 4);
    Console.WriteLine("  código: " + string.Join(" ", Enumerable.Range(0, 48).Select(i => machine.Memory.Read8(h + (uint)i).ToString("X2"))));
}
if (dos is { CdsTable: > 0 })
{
    for (int d = 0; d < Math.Min(dos.LastDrive, 6); d++)
    {
        uint e = dos.CdsEntry(d);
        var path = new System.Text.StringBuilder();
        for (uint i = 0; i < 67 && machine.Cpu.PeekLinear(e + i) != 0; i++) path.Append((char)machine.Cpu.PeekLinear(e + i));
        int flags = machine.Cpu.PeekLinear(e + 0x43) | machine.Cpu.PeekLinear(e + 0x44) << 8;
        Console.WriteLine($"  CDS {(char)('A' + d)}: '{path}' flags={flags:X4}");
    }
}
var crtc = machine.Vga.Crtc;
Console.WriteLine($"Cursor CRTC: forma {crtc[0x0A]:X2}-{crtc[0x0B]:X2}, posición {crtc[0x0E] << 8 | crtc[0x0F]}, altura {(crtc[0x09] & 0x1F) + 1}; BIOS 40:60={machine.Memory.Read16(0x460):X4}");
foreach (int v in new[] { 0x33, 0x74 })
{
    ushort off = machine.Memory.Read16((uint)v * 4), seg = machine.Memory.Read16((uint)v * 4 + 2);
    uint at = ((uint)seg << 4) + off;
    Console.WriteLine($"INT {v:X2}h → {seg:X4}:{off:X4}: " + string.Join(" ", Enumerable.Range(0, 8).Select(i => machine.Memory.Read8(at + (uint)i).ToString("X2"))));
}
uint pc = ((uint)machine.Cpu.CS << 4) + machine.Cpu.IP;
Console.WriteLine("Bytes en CS:IP: " + string.Join(" ", Enumerable.Range(0, 16).Select(i => machine.Memory.Read8(pc + (uint)i).ToString("X2"))));
{
    uint sp = ((uint)machine.Cpu.SS << 4) + machine.Cpu.SP;
    ushort retIp = machine.Memory.Read16(sp), retCs = machine.Memory.Read16(sp + 2);
    uint ret = ((uint)retCs << 4) + retIp;
    Console.WriteLine($"Pila: retorno {retCs:X4}:{retIp:X4} → " + string.Join(" ", Enumerable.Range(0, 16).Select(i => machine.Memory.Read8(ret + (uint)i).ToString("X2"))));
}
Console.WriteLine(new string('-', 80));
foreach (var line in ScreenRenderer.GetTextLines(machine)) Console.WriteLine(line);
Console.WriteLine(new string('-', 80));
return 0;

void DrainRecording()
{
    machine.Mixer.Sync();
    recording!.AddRange(machine.Mixer.Output.DrainMono());
}

// Igual que la aplicación: MachineRunner a tiempo real y un consumidor que pide 20 ms cada 20 ms reales
// (con la misma espera y el mismo AudioPump que AudioOutput). Graba lo que habría llegado a los altavoces.
void RealTime(double seconds, string path)
{
    var runner = new MachineRunner(machine);
    var pump = new Emu.Hardware.Audio.AudioPump { Source = machine.Mixer.Output, Volume = 1 };
    var pcm = new short[Emu.Hardware.Audio.AudioPump.BufferSamples * 2]; // estéreo intercalado
    var scratch = new float[pcm.Length];
    var output = new List<float>();
    double startEmu = machine.Scheduler.NowMs;
    long startInstr = machine.Cpu.InstructionCount, startWrites = machine.Vga.CpuWrites;
    machine.Mixer.Output.Clear();
    runner.Start();
    var clock = Stopwatch.StartNew();
    double next = 80; // waveOut arranca con 4 búferes de silencio en cola
    while (clock.Elapsed.TotalSeconds < seconds)
    {
        double now = clock.Elapsed.TotalMilliseconds;
        if (now < next) { Thread.Sleep(1); continue; }
        for (int wait = 0; wait < 6 && pump.Source.Count < Emu.Hardware.Audio.AudioPump.BufferSamples; wait++) Thread.Sleep(2);
        pump.Fill(pcm, scratch);
        for (int k = 0; k < pcm.Length; k += 2) output.Add((pcm[k] + pcm[k + 1]) / 65536f); // en mono
        next += 20;
    }
    runner.Stop();
    double real = clock.Elapsed.TotalSeconds, emu = (machine.Scheduler.NowMs - startEmu) / 1000;
    Console.WriteLine($"[tiempo real] {real:F1} s reales → {emu:F2} s emulados ({emu / real * 100:F0} %), " +
                      $"{(machine.Cpu.InstructionCount - startInstr) / real / 1e6:F1} MIPS; cortes {pump.Underruns} de {output.Count / Emu.Hardware.Audio.AudioPump.BufferSamples} búferes " +
                      $"({pump.MissingSamples / 44.1:F0} ms rellenados), descartados {pump.DroppedSamples / 44.1:F0} ms; " +
                      $"CPU al {runner.SpeedPercent:F0} %, vídeo {(machine.Vga.CpuWrites - startWrites) / real / 1024:F0} KB/s");
    WriteWav(path, output.ToArray(), 1f);
    Console.WriteLine($"[tiempo real] {path}; {SignalReport(output.ToArray())}");
}

static string SignalReport(float[] s)
{
    if (s.Length == 0) return "vacío";
    double sum = 0, peak = 0, jumps = 0;
    int clipped = 0;
    for (int i = 0; i < s.Length; i++)
    {
        sum += s[i] * s[i];
        peak = Math.Max(peak, Math.Abs(s[i]));
        if (Math.Abs(s[i]) >= 0.999f) clipped++;
        if (i > 0 && Math.Abs(s[i] - s[i - 1]) > 0.5) jumps++;
    }
    return $"RMS {Math.Sqrt(sum / s.Length):F3}, pico {peak:F3}, saturadas {clipped}, saltos >0,5 {jumps}";
}

/// <summary>PNG RGB de 8 bits sin dependencias (zlib de System.IO.Compression y CRC-32 propio).</summary>
static void WritePng(string path, uint[] pixels, int width, int height)
{
    var raw = new MemoryStream();
    for (int y = 0; y < height; y++)
    {
        raw.WriteByte(0); // sin filtro
        for (int x = 0; x < width; x++)
        {
            uint p = pixels[y * width + x];
            raw.WriteByte((byte)(p >> 16)); raw.WriteByte((byte)(p >> 8)); raw.WriteByte((byte)p);
        }
    }
    var z = new MemoryStream();
    using (var zs = new System.IO.Compression.ZLibStream(z, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
        raw.WriteTo(zs);

    using var f = File.Create(path);
    f.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
    void Chunk(string type, byte[] data)
    {
        var len = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        f.Write(len);
        byte[] body = [.. System.Text.Encoding.ASCII.GetBytes(type), .. data];
        f.Write(body);
        uint crc = 0xFFFFFFFF;
        foreach (byte b in body)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }
        var c = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(c, ~crc);
        f.Write(c);
    }
    var ihdr = new byte[13];
    System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
    System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
    ihdr[8] = 8; ihdr[9] = 2; // 8 bits, RGB
    Chunk("IHDR", ihdr);
    Chunk("IDAT", z.ToArray());
    Chunk("IEND", []);
}

static void WriteWav(string path, float[] samples, float gain)
{
    using var w = new BinaryWriter(File.Create(path));
    w.Write("RIFF"u8); w.Write(36 + samples.Length * 2); w.Write("WAVE"u8);
    w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(44100); w.Write(88200); w.Write((short)2); w.Write((short)16);
    w.Write("data"u8); w.Write(samples.Length * 2);
    foreach (float f in samples) w.Write((short)Math.Clamp(f * gain * 32767, -32768, 32767));
}

void Run(double s)
{
    long slice = (long)machine.Scheduler.TicksPerMs;
    bool watch = Environment.GetEnvironmentVariable("EMU_WATCH") == "1";
    for (int ms = 0; ms < s * 1000; ms++)
    {
        machine.Run(slice);
        if (recording != null && ms % 100 == 99) DrainRecording();
        if (watch && ms % 1000 == 999)
        {
            var m = machine.Memory;
            var v = machine.Vga;
            int nonBlank = 0;
            for (uint a = 0xB8000; a < 0xB8FA0; a += 2) if (m.Read8(a) is not (0x20 or 0)) nonBlank++;
            Console.WriteLine($"t={machine.Scheduler.NowMs / 1000:F0}s modo={m.Read8(0x449):X2} filas={m.Read8(0x484) + 1} cur={m.Read8(0x451)},{m.Read8(0x450)} " +
                              $"start={v.Crtc[0x0C]:X2}{v.Crtc[0x0D]:X2} pág={m.Read8(0x462)} noblanco={nonBlank} attr0={m.Read8(0xB8001):X2} CS:IP={machine.Cpu.CS:X4}:{machine.Cpu.IP:X4}");
        }
    }
}

/// <summary>Depuración (--trace-io): A0000h-BFFFFh como siempre, pero registra los accesos desde modo protegido con GC6 ≠ 0Eh.</summary>
sealed class TracingVideoMemory(PcMachine machine) : Emu.Core.Bus.IMemoryDevice
{
    int _logged;
    readonly Emu.Hardware.VgaTextWindow _text = new(machine.Vga, machine.Memory.Ram);

    bool Logging => machine.Cpu.ProtectedMode && !machine.Cpu.Virtual8086 && _logged < 4000;

    public byte Read(uint address)
    {
        byte value = address < 0xB0000 ? machine.Vga.Read(address) : address < 0xC0000 ? _text.Read(address) : machine.Memory.Ram[address];
        if (Logging) Log($"RD {address:X5} → {value:X2}");
        return value;
    }

    public void Write(uint address, byte value)
    {
        if (address < 0xB0000) machine.Vga.Write(address, value); else if (address < 0xC0000) _text.Write(address, value);
        if (Logging) Log($"WR {address:X5} ← {value:X2}");
    }

    void Log(string what)
    {
        _logged++;
        Console.Error.WriteLine($"[mem] {machine.Cpu.CS:X4}:{machine.Cpu.EIP:X8} {what} (GC6={machine.Vga.Graphics[6]:X2} SEQ4={machine.Vga.Sequencer[4]:X2} MAP={machine.Vga.Sequencer[2]:X2})");
    }
}

/// <summary>Depuración (--trace-io): la primera página de RAM, registrando lo que lee el modo protegido (no V86) del área de vídeo del BIOS.</summary>
sealed class TracingLowMemory(PcMachine machine) : Emu.Core.Bus.IMemoryDevice
{
    int _logged;

    public byte Read(uint address)
    {
        byte value = machine.Memory.Ram[address];
        if (address is >= 0x449 and < 0x4B0 && machine.Cpu.ProtectedMode && !machine.Cpu.Virtual8086 && _logged++ < 2000)
            Console.Error.WriteLine($"[bda] {machine.Cpu.CS:X4}:{machine.Cpu.EIP:X8} RD 40:{address - 0x400:X2} → {value:X2}");
        return value;
    }

    public void Write(uint address, byte value) => machine.Memory.Ram[address] = value;
}
