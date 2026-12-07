using System.Text.Json;
using System.Text.Json.Serialization;

namespace Emu.Config;

/// <summary>
/// Rutas de ficheros que se distribuyen con la aplicación (p. ej. los disquetes de instalación en disquetes\). En
/// config.json se guardan relativas a la carpeta de la aplicación para que valgan en cualquier instalación.
/// </summary>
public static class AppPaths
{
    /// <summary>Carpeta de la aplicación (la del ejecutable).</summary>
    public static string AppDirectory { get; set; } = AppContext.BaseDirectory;

    /// <summary>Carpeta de datos del usuario (%APPDATA%\MsDosMemories), donde van los disquetes importados.</summary>
    public static string DataDirectory => Path.GetDirectoryName(ConfigStore.DefaultPath)!;

    /// <summary>Ruta absoluta: las relativas lo son a la carpeta de la aplicación.</summary>
    public static string Resolve(string path) =>
        Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(AppDirectory, path));

    /// <summary>Relativa a la carpeta de la aplicación si está dentro de ella; si no, la ruta tal cual.</summary>
    public static string MakeRelative(string path)
    {
        if (!Path.IsPathRooted(path)) return path;
        string full = Path.GetFullPath(path);
        return IsUnder(full, AppDirectory) ? Path.GetRelativePath(AppDirectory, full).Replace('\\', '/') : path;
    }

    /// <summary>La imagen está en la carpeta de la aplicación o en la de datos (no en otra parte del equipo).</summary>
    public static bool IsInsideApp(string path)
    {
        string full = Resolve(path);
        return IsUnder(full, AppDirectory) || IsUnder(full, DataDirectory);
    }

    static bool IsUnder(string fullPath, string directory)
    {
        string dir = Path.GetFullPath(directory).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        return Path.GetFullPath(fullPath).StartsWith(dir, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Lista de rutas que se guarda relativa a la carpeta de la aplicación y se lee como rutas absolutas.</summary>
public sealed class AppRelativePathListConverter : JsonConverter<List<string>>
{
    public override List<string>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return new List<string>();
        var list = JsonSerializer.Deserialize<List<string>>(ref reader) ?? new List<string>();
        return list.Select(AppPaths.Resolve).ToList();
    }

    public override void Write(Utf8JsonWriter writer, List<string> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (string path in value) writer.WriteStringValue(AppPaths.MakeRelative(path));
        writer.WriteEndArray();
    }
}
