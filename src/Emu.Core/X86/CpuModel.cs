namespace Emu.Core.X86;

/// <summary>Modelo de CPU emulado. El orden importa: las comparaciones &lt;/&gt;= se usan para activar características.</summary>
public enum CpuModel
{
    I8086 = 0,
    I80186 = 1,
    I80286 = 2,
    I80386 = 3,
    I80486 = 4,
}

public enum SegmentRegister
{
    ES = 0,
    CS = 1,
    SS = 2,
    DS = 3,
    FS = 4,
    GS = 5,
}

/// <summary>Fuente de interrupciones externas (el PIC 8259 en la Fase 2).</summary>
/// <summary>Estado "hay una interrupción lista" que el controlador mantiene al día: la CPU lo lee antes de cada instrucción.</summary>
public sealed class InterruptLine
{
    public bool Pending;
}

public interface IInterruptSource
{
    /// <summary>
    /// Si no es null, la CPU consulta <see cref="InterruptLine.Pending"/> (una lectura de memoria) en vez de
    /// <see cref="HasPendingInterrupt"/> (una llamada por interfaz) antes de cada instrucción.
    /// </summary>
    InterruptLine? Line => null;

    bool HasPendingInterrupt { get; }

    /// <summary>Ciclo INTA: devuelve el vector y marca la interrupción como en servicio.</summary>
    byte AcknowledgeInterrupt();
}
