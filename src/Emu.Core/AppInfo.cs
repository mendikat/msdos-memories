namespace Emu.Core;

/// <summary>
/// Nombre de la aplicación. La edición de Microsoft Store (configuración de compilación Store) se llama de otra forma
/// y lleva otro icono, porque «MS-DOS» y su logotipo son marcas de Microsoft.
/// </summary>
public static class AppInfo
{
#if STORE
    // Propiedad y no constante: con una constante, T($"... {Name}") sería un texto fijo y no encontraría su traducción
    public static string Name => "DOS Memories";
#else
    public static string Name => "MS-DOS Memories";
#endif
}
