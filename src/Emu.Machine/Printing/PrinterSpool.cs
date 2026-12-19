using System.Text;
using Emu.Core.Timing;
using Emu.Hardware;

namespace Emu.Machine.Printing;

/// <summary>Formato en que se guarda cada trabajo de impresión.</summary>
public enum PrintFormat
{
    /// <summary>PDF con el texto en Courier, una página por cada salto de página (o cada 66 líneas).</summary>
    Pdf,
    /// <summary>Texto (UTF-8), con los saltos de página como \f.</summary>
    Text,
    /// <summary>Los bytes tal cual los mandó el programa (.prn), para otros programas o impresoras reales.</summary>
    Raw,
}

/// <summary>
/// Cola de la impresora del puerto paralelo: junta lo que imprime el programa y, tras unos segundos sin recibir
/// nada (fin del trabajo), lo guarda en un fichero en <see cref="Folder"/>. Para el PDF y el texto se interpretan los
/// caracteres de control habituales (CR, LF, FF, BS, tabulador) y se descartan las secuencias ESC de las impresoras
/// Epson/IBM (negritas, tipos de letra, gráficos...): queda el texto, con la página de códigos 437.
/// </summary>
public sealed class PrinterSpool : IPrinterOutput
{
    /// <summary>Segundos sin datos que dan el trabajo por terminado.</summary>
    public const double IdleMs = 3000;

    readonly Scheduler _scheduler;
    readonly List<byte> _job = [];
    double _lastByteMs;
    ScheduledEvent? _check;

    public PrinterSpool(Scheduler scheduler, string folder, PrintFormat format)
    {
        _scheduler = scheduler;
        Folder = folder;
        Format = format;
    }

    public string Folder { get; }
    public PrintFormat Format { get; set; }

    /// <summary>Se ha guardado un trabajo (ruta del fichero) o ha fallado (mensaje con «Error:»). Hilo de emulación.</summary>
    public event Action<string>? JobSaved;

    /// <summary>Bytes del trabajo en curso.</summary>
    public int Pending => _job.Count;

    public void Write(byte value)
    {
        if (_job.Count < 64 << 20) _job.Add(value);
        _lastByteMs = _scheduler.NowMs;
        _check ??= _scheduler.Schedule(_scheduler.MsToTicks(IdleMs), CheckIdle);
    }

    void CheckIdle()
    {
        _check = null;
        double idle = _scheduler.NowMs - _lastByteMs;
        if (idle < IdleMs)
        {
            _check = _scheduler.Schedule(_scheduler.MsToTicks(IdleMs - idle), CheckIdle);
            return;
        }
        Flush();
    }

    /// <summary>Guarda ya el trabajo en curso (si hay algo). Devuelve la ruta, o null.</summary>
    public string? Flush()
    {
        _check?.Cancel();
        _check = null;
        if (_job.Count == 0) return null;
        byte[] data = [.. _job];
        _job.Clear();
        try
        {
            Directory.CreateDirectory(Folder);
            string extension = Format switch { PrintFormat.Pdf => ".pdf", PrintFormat.Text => ".txt", _ => ".prn" };
            string path = UniquePath(Path.Combine(Folder, T($"Impresión {DateTime.Now:yyyy-MM-dd HH.mm.ss}")), extension);
            byte[] output = Format switch
            {
                PrintFormat.Pdf => TextPdf.Create(PrinterText.Pages(data)),
                PrintFormat.Text => Encoding.UTF8.GetBytes(string.Join("\f", PrinterText.Pages(data).Select(p => string.Join("\r\n", p) + "\r\n"))),
                _ => data,
            };
            File.WriteAllBytes(path, output);
            JobSaved?.Invoke(path);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            JobSaved?.Invoke(T($"Error: no se pudo guardar la impresión ({ex.Message})"));
            return null;
        }
    }

    static string UniquePath(string stem, string extension)
    {
        string path = stem + extension;
        for (int n = 2; File.Exists(path); n++) path = $"{stem} ({n}){extension}";
        return path;
    }
}

/// <summary>Convierte lo que se manda a una impresora de matriz (ESC/P, IBM Proprinter) en páginas de texto.</summary>
public static class PrinterText
{
    public const int LinesPerPage = 66;

    /// <summary>Páginas de líneas de texto (Unicode) a partir de los bytes del trabajo.</summary>
    public static List<List<string>> Pages(byte[] data)
    {
        var pages = new List<List<string>>();
        var page = new List<string>();
        var line = new StringBuilder();
        int column = 0;

        void PutChar(char c)
        {
            while (line.Length < column) line.Append(' ');
            if (column < line.Length)
            {
                if (c != ' ') line[column] = c; // sobreimpresión (CR sin LF): lo nuevo se ve encima
            }
            else line.Append(c);
            column++;
        }
        void EndLine()
        {
            page.Add(line.ToString().TrimEnd());
            line.Clear();
            column = 0;
            if (page.Count >= LinesPerPage) EndPage();
        }
        void EndPage()
        {
            pages.Add(page);
            page = [];
        }

        for (int i = 0; i < data.Length; i++)
        {
            byte b = data[i];
            switch (b)
            {
                case 0x0A: EndLine(); break;
                case 0x0D: column = 0; break;
                case 0x0C:
                    if (line.Length > 0) EndLine();
                    EndPage();
                    break;
                case 0x08: column = Math.Max(0, column - 1); break;
                case 0x09: column = (column / 8 + 1) * 8; break;
                case 0x1B: i += EscapeLength(data, i); break;
                default:
                    if (b >= 0x20) PutChar(Cp437[b]);
                    break; // SO, SI, DC2, DC4... (anchura de letra) no cambian el texto
            }
        }
        if (line.Length > 0) EndLine();
        if (page.Count > 0 || pages.Count == 0) pages.Add(page);
        // Un salto de página al final deja una página vacía que no se imprime
        if (pages.Count > 1 && pages[^1].Count == 0) pages.RemoveAt(pages.Count - 1);
        return pages;
    }

    /// <summary>Bytes que siguen a un ESC en <paramref name="at"/> y forman parte de la secuencia.</summary>
    static int EscapeLength(byte[] data, int at)
    {
        if (at + 1 >= data.Length) return 0;
        byte cmd = data[at + 1];
        int Count(int fixedParams) => Math.Min(1 + fixedParams, data.Length - at - 1);
        int DataBlock(int headerParams, int lengthAt, int multiplier)
        {
            // Gráficos: nL nH (y antes, otros parámetros) seguidos de n × multiplicador bytes
            if (at + 1 + lengthAt + 2 >= data.Length) return data.Length - at - 1;
            int n = data[at + 1 + lengthAt + 1] | data[at + 1 + lengthAt + 2] << 8;
            return Math.Min(1 + headerParams + n * multiplier, data.Length - at - 1);
        }
        int UntilNul()
        {
            int j = at + 2;
            while (j < data.Length && data[j] != 0) j++;
            return Math.Min(j - at, data.Length - at - 1);
        }
        return cmd switch
        {
            (byte)'K' or (byte)'L' or (byte)'Y' or (byte)'Z' => DataBlock(2, 0, 1),
            (byte)'*' => DataBlock(3, 1, data.Length > at + 2 && data[at + 2] >= 32 ? 3 : 1),
            (byte)'D' or (byte)'B' => UntilNul(),
            (byte)'$' or (byte)'\\' => Count(2),
            (byte)'-' or (byte)'W' or (byte)'x' or (byte)'w' or (byte)'S' or (byte)'U' or (byte)'!' or (byte)'3'
                or (byte)'A' or (byte)'J' or (byte)'N' or (byte)'Q' or (byte)'l' or (byte)'R' or (byte)'t' or (byte)'C'
                or (byte)'p' or (byte)'k' or (byte)'a' or (byte)'r' or (byte)'+' or (byte)'I' or (byte)'j' or (byte)'f' => Count(1),
            _ => Count(0),
        };
    }

    /// <summary>Página de códigos 437 completa.</summary>
    public static readonly char[] Cp437 = BuildCp437();

    static char[] BuildCp437()
    {
        const string high =
            "ÇüéâäàåçêëèïîìÄÅÉæÆôöòûùÿÖÜ¢£¥₧ƒáíóúñÑªº¿⌐¬½¼¡«»░▒▓│┤╡╢╖╕╣║╗╝╜╛┐└┴┬├─┼╞╟╚╔╩╦╠═╬╧╨╤╥╙╘╒╓╫╪┘┌█▄▌▐▀" +
            "αßΓπΣσµτΦΘΩδ∞φε∩≡±≥≤⌠⌡÷≈°∙·√ⁿ²■ ";
        var table = new char[256];
        for (int i = 0; i < 128; i++) table[i] = (char)i;
        for (int i = 0; i < 128; i++) table[128 + i] = high[i];
        return table;
    }
}
