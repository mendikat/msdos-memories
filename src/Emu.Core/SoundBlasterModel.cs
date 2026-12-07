namespace Emu.Core;

/// <summary>Modelo de Sound Blaster emulado.</summary>
public enum SoundBlasterModel
{
    /// <summary>Sound Blaster 2.0 (DSP 2.01): 8 bits mono hasta 44 kHz, OPL2. Tipo T3 en la variable BLASTER.</summary>
    Sb2,
    /// <summary>Sound Blaster Pro 2 (DSP 3.02): 8 bits estéreo hasta 22 kHz, mezclador CT1345, OPL3. Tipo T4.</summary>
    SbPro2,
    /// <summary>Sound Blaster 16 (DSP 4.05): 16 bits estéreo hasta 44 kHz, DMA de 16 bits, mezclador CT1745, OPL3. Tipo T6.</summary>
    Sb16,
}
