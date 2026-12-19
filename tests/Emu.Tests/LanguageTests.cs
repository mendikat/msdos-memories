using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Emu.Config;
using Emu.Core;
using Emu.Machine.Input;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Emu.Tests;

/// <summary>El idioma es global: estos tests no van en paralelo con los que comprueban mensajes en español.</summary>
[CollectionDefinition("Idioma", DisableParallelization = true)]
public class LanguageCollection;

[Collection("Idioma")]
public partial class LanguageTests
{
    static string SourceDirectory([CallerFilePath] string path = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", "..", "src"));

    static IEnumerable<string> Files(string pattern) =>
        Directory.EnumerateFiles(SourceDirectory(), pattern, SearchOption.AllDirectories)
            .Where(f => !BuildOutput().IsMatch(f) && Path.GetFileName(f) is not ("Lang.cs" or "EnglishTexts.cs"));

    static void InEnglish(Action action)
    {
        Lang.Current = UiLanguage.English;
        try { action(); }
        finally { Lang.Current = UiLanguage.Spanish; }
    }

    /// <summary>Clave de un texto fijo o interpolado (o de una suma de ellos), o null si no es ninguna de las dos cosas.</summary>
    static string? Key(ExpressionSyntax expression)
    {
        var parts = new List<ExpressionSyntax>();
        void Flatten(ExpressionSyntax e)
        {
            if (e is BinaryExpressionSyntax sum && sum.IsKind(SyntaxKind.AddExpression)) { Flatten(sum.Left); Flatten(sum.Right); }
            else parts.Add(e);
        }
        Flatten(expression);

        // Con texto interpolado, todos los sumandos deben serlo: si no, C# compone la cadena antes de traducirla
        if (parts.All(p => p.IsKind(SyntaxKind.StringLiteralExpression)))
            return string.Concat(parts.Select(p => ((LiteralExpressionSyntax)p).Token.ValueText));
        if (!parts.All(p => p is InterpolatedStringExpressionSyntax)) return null;

        var key = new StringBuilder();
        int n = 0;
        foreach (var content in parts.SelectMany(p => ((InterpolatedStringExpressionSyntax)p).Contents))
            if (content is InterpolatedStringTextSyntax text) key.Append(text.TextToken.ValueText);
            else
            {
                string? format = ((InterpolationSyntax)content).FormatClause?.FormatStringToken.ValueText;
                key.Append('{').Append(n++).Append(format is null ? "" : ":" + format).Append('}');
            }
        return key.ToString();
    }

    /// <summary>Todos los textos traducibles del código (T y N) y del XAML (l:Tr), con el sitio donde están.</summary>
    static Dictionary<string, string> UsedTexts(List<string> malformed)
    {
        var used = new Dictionary<string, string>();
        foreach (string file in Files("*.cs"))
        {
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();
            foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (call.Expression is not IdentifierNameSyntax { Identifier.ValueText: "T" or "N" }) continue;
                var argument = call.ArgumentList.Arguments[0].Expression;
                string where = $"{Path.GetFileName(file)}:{call.GetLocation().GetLineSpan().StartLinePosition.Line + 1}";
                if (Key(argument) is { } key) used.TryAdd(key, where);
                else if (argument.DescendantNodesAndSelf().Any(n => n is InterpolatedStringExpressionSyntax)) malformed.Add(where);
            }
        }
        foreach (string file in Files("*.xaml"))
            foreach (Match m in XamlText().Matches(File.ReadAllText(file)))
                used.TryAdd(WebUtility.HtmlDecode(Regex.Replace(m.Groups[1].Value, @"\\(.)", "$1")), Path.GetFileName(file));
        return used;
    }

    [Fact]
    public void EveryTextHasAnEnglishTranslation()
    {
        var malformed = new List<string>();
        var used = UsedTexts(malformed);
        Assert.True(used.Count > 500, $"Solo se han encontrado {used.Count} textos");
        Assert.Empty(malformed);

        var missing = used.Where(t => Letters().IsMatch(Placeholder().Replace(t.Key, "")) && !EnglishTexts.All.ContainsKey(t.Key));
        Assert.Empty(missing.Select(t => $"{t.Value}: {t.Key}"));

        var unused = EnglishTexts.All.Keys.Except(used.Keys).Except(PcKeys.Names);
        Assert.Empty(unused);
    }

    [Fact]
    public void TranslationsKeepPlaceholdersAndFileFilters()
    {
        foreach (var (spanish, english) in EnglishTexts.All)
        {
            static string[] Indexes(string text) => [.. Placeholder().Matches(text).Select(m => m.Groups[1].Value).Order()];
            Assert.Equal(Indexes(spanish), Indexes(english));
            Assert.Equal(spanish.Count(c => c == '|'), english.Count(c => c == '|'));
        }
    }

    /// <summary>Textos visibles del XAML que se han quedado sin marcar.</summary>
    [Fact]
    public void XamlHasNoUntranslatedTexts()
    {
        string[] same = ["MS-DOS Memories", "COM1", "Javi Urrutia", "Mendikat", "Zip...", "Alt+F4", "IDIOMA / LANGUAGE"];
        var plain = Files("*.xaml").SelectMany(f => XamlPlainText().Matches(File.ReadAllText(f)).Select(m => (File: Path.GetFileName(f), Text: m.Groups[1].Value)))
            .Where(t => !same.Contains(t.Text));
        Assert.Empty(plain);
    }

    [Fact]
    public void T_TranslatesFixedAndInterpolatedTexts() => InEnglish(() =>
    {
        Assert.Equal("Full screen", Lang.T("Pantalla completa"));
        Assert.Equal("Volume 80%", Lang.T($"Volumen {80} %"));
        Assert.Equal("1.5 MB image", Lang.T($"Imagen de {1.5:N1} MB"));
        Assert.Equal("texto {sin} traducir 3", Lang.T($"texto {{sin}} traducir {3}"));
    });

    [Fact]
    public void SpanishIsTheDefaultAndLeavesTextsAsTheyAre()
    {
        Assert.Equal(UiLanguage.Spanish, new EmulatorConfig().Language);
        Assert.Equal(UiLanguage.Spanish, ConfigStore.Deserialize("{}").Language); // config.json anterior a los idiomas
        Assert.Equal("Volumen 80 %", Lang.T($"Volumen {80} %"));
    }

    [Theory]
    [InlineData("es-ES", UiLanguage.Spanish)]
    [InlineData("es-MX", UiLanguage.Spanish)]
    [InlineData("eu-ES", UiLanguage.Spanish)]
    [InlineData("en-US", UiLanguage.English)]
    [InlineData("de-DE", UiLanguage.English)]
    public void StoreEdition_StartsInTheLanguageOfWindows(string windows, UiLanguage expected) =>
        Assert.Equal(expected, ConfigStore.LanguageFor(System.Globalization.CultureInfo.GetCultureInfo(windows)));

    [Fact]
    public void Language_IsSavedInTheConfiguration()
    {
        string json = ConfigStore.Serialize(new EmulatorConfig { Language = UiLanguage.English });
        Assert.Contains("\"language\": \"English\"", json);
        Assert.Equal(UiLanguage.English, ConfigStore.Deserialize(json).Language);
    }

    [Fact]
    public void ConfigurationProblemsAreTranslated() => InEnglish(() =>
    {
        var config = new EmulatorConfig();
        config.Machine.MemoryMB = 100;
        Assert.Contains("The memory must be between 1 and 64 MB.", ConfigStore.Validate(config, checkFiles: false));
    });

    [GeneratedRegex(@"[\\/](obj|bin)[\\/]")]
    private static partial Regex BuildOutput();

    [GeneratedRegex(@"\{l:Tr '((?:[^'\\]|\\.)*)'\}")]
    private static partial Regex XamlText();

    [GeneratedRegex(@"\s(?:Text|Header|Content|ToolTip|Title|InputGestureText)=""([^{&""][^""]*\p{L}{2}[^""]*)""")]
    private static partial Regex XamlPlainText();

    [GeneratedRegex(@"\{(\d+)[^}]*\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\p{L}")]
    private static partial Regex Letters();
}
