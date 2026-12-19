using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace Emu.Core;

/// <summary>Idioma de la interfaz.</summary>
public enum UiLanguage
{
    Spanish,
    English,
}

/// <summary>
/// Textos que ve el usuario. En el código se escriben en español y <see cref="T(string)"/> los traduce al idioma
/// elegido; las traducciones están en <see cref="EnglishTexts"/>, con el texto español como clave (con {0}, {1}... en
/// el lugar de los valores). Un texto sin traducción se queda en español; un test comprueba que no falte ninguno.
/// </summary>
public static class Lang
{
    static readonly CultureInfo EnglishCulture = CultureInfo.GetCultureInfo("en-US");

    static volatile UiLanguage _current = UiLanguage.Spanish;

    /// <summary>Idioma actual. Lo leen todos los hilos; se cambia desde el de la interfaz.</summary>
    public static UiLanguage Current
    {
        get => _current;
        set => _current = value;
    }

    /// <summary>Formato de los números y las fechas dentro de los textos: en español, el de Windows.</summary>
    static CultureInfo Culture => _current == UiLanguage.English ? EnglishCulture : CultureInfo.CurrentCulture;

    /// <summary>Traduce un texto fijo.</summary>
    public static string T(string text) =>
        _current == UiLanguage.English && EnglishTexts.All.TryGetValue(text, out string? translated) ? translated : text;

    /// <summary>Traduce un texto con valores intercalados: <c>T($"Quedan {n} MB")</c> busca «Quedan {0} MB».</summary>
    public static string T(TextTemplate text) => string.Format(Culture, T(text.Format), text.Arguments);

    /// <summary>Marca un texto de una tabla estática para traducirlo más tarde, al mostrarlo, con <see cref="T(string)"/>.</summary>
    public static string N(string text) => text;
}

/// <summary>Cadena interpolada sin componer: el formato («Quedan {0} MB») por un lado y los valores por otro.</summary>
[InterpolatedStringHandler]
public readonly ref struct TextTemplate(int literalLength, int formattedCount)
{
    readonly StringBuilder _format = new(literalLength + formattedCount * 4);
    readonly List<object?> _arguments = new(formattedCount);

    public string Format => _format.ToString();
    public object?[] Arguments => [.. _arguments];

    public void AppendLiteral(string text) => _format.Append(text.Replace("{", "{{").Replace("}", "}}"));

    public void AppendFormatted<V>(V value, string? format = null)
    {
        _format.Append('{').Append(_arguments.Count);
        if (format != null) _format.Append(':').Append(format);
        _format.Append('}');
        _arguments.Add(value);
    }
}
