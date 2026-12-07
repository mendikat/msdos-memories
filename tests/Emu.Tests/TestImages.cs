namespace Emu.Tests;

/// <summary>Imágenes reales de MS-DOS para las pruebas de integración (no están en el repositorio).</summary>
static class TestImages
{
    /// <summary>Carpeta configurable con EMU_DOS_IMAGES; por defecto la de las imágenes de DOSBox.</summary>
    public static string Directory =>
        Environment.GetEnvironmentVariable("EMU_DOS_IMAGES") ?? @"F:\programas\emuladores\dosbox\dos";

    public static string Path(string name) => System.IO.Path.Combine(Directory, name);

    public static bool Exists(string name) => File.Exists(Path(name));
}

/// <summary>Fact que se omite si no está la imagen de disco indicada.</summary>
sealed class SkippableImageFactAttribute : FactAttribute
{
    public SkippableImageFactAttribute(string image)
    {
        if (!TestImages.Exists(image)) Skip = $"No está {TestImages.Path(image)} (define EMU_DOS_IMAGES)";
    }
}

/// <summary>Theory que se omite si no está la carpeta de imágenes.</summary>
sealed class SkippableImageTheoryAttribute : TheoryAttribute
{
    public SkippableImageTheoryAttribute()
    {
        if (!System.IO.Directory.Exists(TestImages.Directory)) Skip = $"No está {TestImages.Directory} (define EMU_DOS_IMAGES)";
    }
}
