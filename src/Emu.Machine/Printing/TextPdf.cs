using System.Globalization;
using System.Text;

namespace Emu.Machine.Printing;

/// <summary>
/// PDF mínimo de texto monoespaciado (Courier, una de las 14 fuentes estándar: no hace falta incrustarla) en A4.
/// Si alguna línea pasa de 80 columnas (letra condensada, 132 columnas) se reduce el tamaño para que quepa.
/// Los caracteres que no existen en WinAnsi (los de dibujo de cajas de la página 437) se aproximan con ASCII.
/// </summary>
public static class TextPdf
{
    const double PageWidth = 595.28, PageHeight = 841.89, Margin = 50;

    public static byte[] Create(IReadOnlyList<IReadOnlyList<string>> pages)
    {
        int columns = Math.Max(80, pages.SelectMany(p => p).Select(l => l.Length).DefaultIfEmpty(0).Max());
        double size = Math.Min(10, (PageWidth - 2 * Margin) / (0.6 * columns));
        double leading = Math.Min(size * 1.15, (PageHeight - 2 * Margin) / PrinterText.LinesPerPage);

        var objects = new List<byte[]>();
        // 1: catálogo, 2: árbol de páginas, 3: fuente; después, por página, el objeto página y su contenido
        var pageIds = new List<int>();
        var contents = new List<byte[]>();
        IReadOnlyList<IReadOnlyList<string>> all = pages.Count == 0 ? [Array.Empty<string>()] : pages;
        foreach (var page in all)
        {
            var text = new StringBuilder();
            text.Append(Invariant($"BT /F1 {size:0.##} Tf {leading:0.##} TL {Margin:0.##} {PageHeight - Margin - size:0.##} Td\n"));
            foreach (string line in page) text.Append('(').Append(Escape(line)).Append(") Tj T*\n");
            text.Append("ET\n");
            contents.Add(Latin1(text.ToString()));
        }

        objects.Add(Latin1("<< /Type /Catalog /Pages 2 0 R >>"));
        objects.Add([]); // árbol de páginas: se rellena al conocer los números
        objects.Add(Latin1("<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding >>"));
        foreach (var content in contents)
        {
            int pageId = objects.Count + 1, contentId = objects.Count + 2;
            pageIds.Add(pageId);
            objects.Add(Latin1(Invariant($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {PageWidth:0.##} {PageHeight:0.##}] ") +
                               $"/Resources << /Font << /F1 3 0 R >> >> /Contents {contentId} 0 R >>"));
            var stream = new List<byte>();
            stream.AddRange(Latin1($"<< /Length {content.Length} >>\nstream\n"));
            stream.AddRange(content);
            stream.AddRange(Latin1("\nendstream"));
            objects.Add([.. stream]);
        }
        objects[1] = Latin1($"<< /Type /Pages /Kids [{string.Join(" ", pageIds.Select(id => $"{id} 0 R"))}] /Count {pageIds.Count} >>");

        var pdf = new MemoryStream();
        void Put(string s) => pdf.Write(Latin1(s));
        Put("%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");
        var offsets = new List<long>();
        for (int i = 0; i < objects.Count; i++)
        {
            offsets.Add(pdf.Position);
            Put($"{i + 1} 0 obj\n");
            pdf.Write(objects[i]);
            Put("\nendobj\n");
        }
        long xref = pdf.Position;
        Put($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (long offset in offsets) Put($"{offset:D10} 00000 n \n");
        Put($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return pdf.ToArray();
    }

    static string Invariant(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);

    static readonly Encoding WinAnsi = CreateWinAnsi();

    static Encoding CreateWinAnsi()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(1252, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback);
        }
        catch (Exception) { return Encoding.Latin1; }
    }

    static byte[] Latin1(string s) => Encoding.Latin1.GetBytes(s);

    /// <summary>Línea como cadena PDF: WinAnsi, con \ ( ) escapados y las cajas aproximadas.</summary>
    static string Escape(string line)
    {
        var sb = new StringBuilder(line.Length);
        foreach (char c in line)
        {
            char mapped = Approximate(c);
            byte[] bytes = WinAnsi.GetBytes([mapped]);
            byte b = bytes.Length == 1 ? bytes[0] : (byte)'?';
            if (b is (byte)'\\' or (byte)'(' or (byte)')') sb.Append('\\');
            sb.Append((char)b); // Latin1 al escribir: el byte tal cual
        }
        return sb.ToString();
    }

    static char Approximate(char c) => c switch
    {
        '─' or '═' => '-',
        '│' or '║' => '|',
        '┌' or '┐' or '└' or '┘' or '├' or '┤' or '┬' or '┴' or '┼' or '╔' or '╗' or '╚' or '╝' or '╠' or '╣' or '╦' or '╩' or '╬'
            or '╒' or '╓' or '╕' or '╖' or '╘' or '╙' or '╛' or '╜' or '╞' or '╟' or '╡' or '╢' or '╤' or '╥' or '╧' or '╨' or '╪' or '╫' => '+',
        '░' or '▒' or '▓' or '█' or '▄' or '▀' or '▌' or '▐' or '■' => '#',
        ' ' => ' ',
        _ => c,
    };
}
