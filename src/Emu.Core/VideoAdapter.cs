namespace Emu.Core;

/// <summary>
/// Tarjeta de vídeo que ve el software. De la EGA en adelante el hardware emulado es siempre una VGA (la CGA, la Tandy y
/// la Hercules tienen el suyo: Emu.Hardware.ClassicVideo); lo que cambia es lo que declara la BIOS (INT 10h AH=12h/1Ah/1Bh/4Fh), los modos que acepta y la geometría del texto. Así los juegos que detectan
/// la tarjeta por la BIOS eligen sus gráficos CGA o EGA.
/// </summary>
public enum VideoAdapter
{
    /// <summary>VGA con BIOS VESA (VBE 1.2): modos SVGA de 256 colores hasta 1024×768.</summary>
    Svga,
    /// <summary>VGA de IBM: hasta el modo 13h (320×200, 256 colores) y 640×480 en 16 colores.</summary>
    Vga,
    /// <summary>EGA con monitor de color mejorado: texto de 8×14 en 640×350, modos 0Dh, 0Eh y 10h.</summary>
    Ega,
    /// <summary>CGA: texto de 8×8 en 640×200, 320×200 en 4 colores y 640×200 en 2 colores.</summary>
    Cga,
    /// <summary>
    /// S3 Trio64 con 2 MB: BIOS VESA 2.0 (256 colores, 15/16 y 32 bits, búfer lineal), registros S3 y acelerador 2D,
    /// la que reconocen los controladores de Windows 3.x.
    /// </summary>
    S3Trio64,
    /// <summary>
    /// Tandy 1000: la CGA ampliada de la PCjr (160×200 y 320×200 en 16 colores, 640×200 en 4) y el sonido de tres voces.
    /// </summary>
    Tandy,
    /// <summary>Hercules: texto monocromo de MDA (720×350) y gráficos de 720×348 en blanco y negro.</summary>
    Hercules,
}
