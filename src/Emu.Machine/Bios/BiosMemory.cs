namespace Emu.Machine.Bios;

/// <summary>
/// Acceso del BIOS emulado a la memoria. Las direcciones son lineales (segmento × 16 + desplazamiento)
/// y pasan por la paginación de la CPU si está activa: con EMM386 cargado, DOS corre en V86 y los búferes
/// (por ejemplo los de INT 13h en bloques de memoria superior) pueden estar en otra dirección física.
/// </summary>
sealed class BiosMemory(PcMachine machine)
{
    public byte Read8(uint linear) => machine.Cpu.PeekLinear(linear);

    public void Write8(uint linear, byte value) => machine.Cpu.PokeLinear(linear, value);

    public ushort Read16(uint linear) => (ushort)(Read8(linear) | Read8(linear + 1) << 8);

    public void Write16(uint linear, ushort value)
    {
        Write8(linear, (byte)value);
        Write8(linear + 1, (byte)(value >> 8));
    }

    public uint Read32(uint linear) => (uint)(Read16(linear) | Read16(linear + 2) << 16);

    public void Write32(uint linear, uint value)
    {
        Write16(linear, (ushort)value);
        Write16(linear + 2, (ushort)(value >> 16));
    }

    /// <summary>RAM física (para inicializaciones del POST y del modo de vídeo, sin paginación).</summary>
    public byte[] Ram => machine.Memory.Ram;

    public void Load(uint physical, ReadOnlySpan<byte> data) => machine.Memory.Load(physical, data);

    public void SetReadOnly(uint start, uint length, bool readOnly) => machine.Memory.SetReadOnly(start, length, readOnly);

    public bool A20Enabled
    {
        get => machine.Memory.A20Enabled;
        set => machine.Memory.A20Enabled = value;
    }
}
