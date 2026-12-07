using System.Globalization;
using System.Text;

namespace Emu.HostFs;

/// <summary>Nombres de DOS: página de códigos 850, formato 8.3, formato FCB y comodines.</summary>
public static class DosNames
{
    static DosNames() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>Página de códigos de los nombres en DOS (850, la que usan las imágenes en español).</summary>
    public static Encoding CodePage { get; } = GetCodePage();

    static Encoding GetCodePage()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(850, EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback);
    }

    const string AllowedSymbols = "!#$%&'()-@^_`{}~";

    /// <summary>Carácter válido en un nombre corto de DOS (ya en mayúsculas).</summary>
    public static bool IsValidChar(char c)
    {
        if (c is >= 'A' and <= 'Z' or >= '0' and <= '9') return true;
        if (AllowedSymbols.Contains(c)) return true;
        if (c < 0x80) return false;
        // Letras acentuadas y ñ representables en la página 850
        try { return CodePage.GetByteCount(c.ToString()) == 1 && char.IsLetter(c); }
        catch (EncoderFallbackException) { return false; }
    }

    /// <summary>¿Es ya un nombre 8.3 válido (en mayúsculas)?</summary>
    public static bool IsValid83(string name)
    {
        if (name is "." or "..") return true;
        int dot = name.IndexOf('.');
        string baseName = dot < 0 ? name : name[..dot];
        string ext = dot < 0 ? "" : name[(dot + 1)..];
        if (baseName.Length is < 1 or > 8 || ext.Length > 3 || ext.Contains('.')) return false;
        if (dot >= 0 && ext.Length == 0) return false;
        return baseName.All(IsValidChar) && ext.All(IsValidChar);
    }

    /// <summary>"FILE.TXT" → "FILE    TXT" (11 caracteres, relleno con espacios).</summary>
    public static string ToFcb(string name)
    {
        if (name is "." or "..") return name.PadRight(11);
        int dot = name.IndexOf('.');
        string baseName = dot < 0 ? name : name[..dot];
        string ext = dot < 0 ? "" : name[(dot + 1)..];
        return baseName.PadRight(8)[..8] + ext.PadRight(3)[..3];
    }

    /// <summary>"FILE    TXT" → "FILE.TXT".</summary>
    public static string FromFcb(string fcb)
    {
        string baseName = fcb[..8].TrimEnd();
        string ext = fcb[8..].TrimEnd();
        return ext.Length > 0 ? $"{baseName}.{ext}" : baseName;
    }

    /// <summary>Compara un nombre en formato FCB con una plantilla FCB ('?' = cualquier carácter).</summary>
    public static bool MatchesTemplate(string fcbName, string template)
    {
        for (int i = 0; i < 11; i++)
        {
            char t = template[i];
            if (t != '?' && char.ToUpperInvariant(t) != char.ToUpperInvariant(fcbName[i])) return false;
        }
        return true;
    }

    /// <summary>Quita acentos que no existan en la página 850 y sustituye lo no válido por '_'.</summary>
    public static string Sanitize(string part)
    {
        var sb = new StringBuilder();
        foreach (char raw in part.ToUpperInvariant())
        {
            if (raw is ' ' or '.') continue;
            if (IsValidChar(raw)) { sb.Append(raw); continue; }
            string decomposed = raw.ToString().Normalize(NormalizationForm.FormD);
            char basic = decomposed.FirstOrDefault(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark);
            sb.Append(basic != default && IsValidChar(char.ToUpperInvariant(basic)) ? char.ToUpperInvariant(basic) : '_');
        }
        return sb.ToString();
    }

    public static ushort ToDosTime(DateTime t) => (ushort)((t.Hour << 11) | (t.Minute << 5) | (t.Second / 2));

    public static ushort ToDosDate(DateTime t)
    {
        int year = Math.Clamp(t.Year, 1980, 2107);
        return (ushort)(((year - 1980) << 9) | (t.Month << 5) | t.Day);
    }

    public static DateTime FromDos(ushort date, ushort time)
    {
        try
        {
            return new DateTime(1980 + (date >> 9), Math.Max(1, (date >> 5) & 0x0F), Math.Max(1, date & 0x1F),
                time >> 11, (time >> 5) & 0x3F, (time & 0x1F) * 2);
        }
        catch (ArgumentOutOfRangeException)
        {
            return DateTime.Now;
        }
    }
}
