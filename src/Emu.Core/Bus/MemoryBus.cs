using System.Runtime.CompilerServices;

namespace Emu.Core.Bus;

/// <summary>Dispositivo mapeado en memoria (VGA, ROM con lógica, etc.). Recibe direcciones físicas.</summary>
public interface IMemoryDevice
{
    byte Read(uint address);
    void Write(uint address, byte value);
}

/// <summary>Zona sin dispositivo: las lecturas devuelven FFh y las escrituras se pierden.</summary>
public sealed class OpenBus : IMemoryDevice
{
    public static readonly OpenBus Instance = new();
    public byte Read(uint address) => 0xFF;
    public void Write(uint address, byte value) { }
}

/// <summary>
/// Espacio de direcciones físico. RAM plana más dispositivos mapeados por páginas de 4 KB.
/// La máscara de direcciones modela el bus de 20 bits del 8086 (y la puerta A20 en 286+).
/// </summary>
public sealed class MemoryBus
{
    public const int PageShift = 12;
    public const uint PageSize = 1u << PageShift;

    readonly byte[] _ram;
    readonly IMemoryDevice?[] _devices;
    readonly bool[] _readOnly;
    readonly uint _busMask;
    uint _addressMask;

    /// <param name="ramSize">Bytes de RAM instalada (empieza en la dirección 0).</param>
    /// <param name="addressBits">Ancho del bus: 20 (8086/186), 24 (286) o 32 (386).</param>
    public MemoryBus(int ramSize, int addressBits)
    {
        if (addressBits is < 20 or > 32) throw new ArgumentOutOfRangeException(nameof(addressBits));
        _ram = new byte[ramSize];
        _busMask = addressBits == 32 ? 0xFFFFFFFFu : (1u << addressBits) - 1;
        _addressMask = _busMask;
        long pages = ((long)_busMask + 1) >> PageShift;
        _devices = new IMemoryDevice?[pages];
        _readOnly = new bool[pages];
    }

    public byte[] Ram => _ram;
    public uint BusMask => _busMask;

    /// <summary>Puerta A20. Desactivada, la línea 20 queda forzada a 0 (comportamiento 8086 con wrap a 1 MB).</summary>
    public bool A20Enabled
    {
        get => (_addressMask & 0x100000) != 0;
        set
        {
            _addressMask = value ? _busMask : _busMask & ~0x100000u;
            Generation++;
        }
    }

    /// <summary>Cambia cada vez que varía la correspondencia de direcciones (A20, dispositivos): invalida cachés de la CPU.</summary>
    public int Generation { get; private set; }

    /// <summary>
    /// Si la página física que contiene <paramref name="address"/> es RAM normal (sin dispositivo), devuelve el índice
    /// en <see cref="Ram"/> de su primer byte. La usa la caché de búsqueda de instrucciones de la CPU.
    /// </summary>
    public bool TryGetRamPage(uint address, out int pageStart)
    {
        uint a = (address & _addressMask) & ~(PageSize - 1);
        pageStart = (int)a;
        return _devices[a >> PageShift] == null && a + PageSize <= (uint)_ram.Length;
    }

    public byte Read8(uint address)
    {
        address &= _addressMask;
        var dev = _devices[address >> PageShift];
        if (dev != null) return dev.Read(address);
        return address < (uint)_ram.Length ? _ram[address] : (byte)0xFF;
    }

    public void Write8(uint address, byte value)
    {
        address &= _addressMask;
        uint page = address >> PageShift;
        var dev = _devices[page];
        if (dev != null) { dev.Write(address, value); return; }
        if (_readOnly[page]) return;
        if (address < (uint)_ram.Length) _ram[address] = value;
    }

    // Accesos de 16 y 32 bits: si caen enteros dentro de una página de RAM normal se leen de una vez.
    // Dentro de una página la máscara A20 afecta igual a todos los bytes, así que basta con enmascarar el primero.

    public ushort Read16(uint address)
    {
        uint a = address & _addressMask;
        if ((a & (PageSize - 1)) <= PageSize - 2 && a < (uint)_ram.Length - 1 && _devices[a >> PageShift] == null)
            return Unsafe.ReadUnaligned<ushort>(ref _ram[a]);
        return (ushort)(Read8(address) | (Read8(address + 1) << 8));
    }

    public void Write16(uint address, ushort value)
    {
        uint a = address & _addressMask;
        if ((a & (PageSize - 1)) <= PageSize - 2 && a < (uint)_ram.Length - 1 && _devices[a >> PageShift] == null && !_readOnly[a >> PageShift])
        {
            Unsafe.WriteUnaligned(ref _ram[a], value);
            return;
        }
        Write8(address, (byte)value);
        Write8(address + 1, (byte)(value >> 8));
    }

    public uint Read32(uint address)
    {
        uint a = address & _addressMask;
        if ((a & (PageSize - 1)) <= PageSize - 4 && a < (uint)_ram.Length - 3 && _devices[a >> PageShift] == null)
            return Unsafe.ReadUnaligned<uint>(ref _ram[a]);
        return Read8(address) | (uint)Read8(address + 1) << 8 | (uint)Read8(address + 2) << 16 | (uint)Read8(address + 3) << 24;
    }

    public void Write32(uint address, uint value)
    {
        uint a = address & _addressMask;
        if ((a & (PageSize - 1)) <= PageSize - 4 && a < (uint)_ram.Length - 3 && _devices[a >> PageShift] == null && !_readOnly[a >> PageShift])
        {
            Unsafe.WriteUnaligned(ref _ram[a], value);
            return;
        }
        Write8(address, (byte)value);
        Write8(address + 1, (byte)(value >> 8));
        Write8(address + 2, (byte)(value >> 16));
        Write8(address + 3, (byte)(value >> 24));
    }

    /// <summary>RAM instalada en bytes.</summary>
    public int RamSize => _ram.Length;

    /// <summary>Mapea un dispositivo sobre un rango alineado a páginas de 4 KB.</summary>
    public void Map(uint start, uint length, IMemoryDevice? device)
    {
        CheckRange(start, length);
        for (uint p = start >> PageShift; p < (start + length) >> PageShift; p++) _devices[p] = device;
        Generation++;
    }

    /// <summary>Marca un rango de RAM como ROM (las escrituras de la CPU se ignoran).</summary>
    public void SetReadOnly(uint start, uint length, bool readOnly)
    {
        CheckRange(start, length);
        for (uint p = start >> PageShift; p < (start + length) >> PageShift; p++) _readOnly[p] = readOnly;
    }

    /// <summary>Copia datos directamente a RAM, ignorando la protección de solo lectura (carga de ROM).</summary>
    public void Load(uint address, ReadOnlySpan<byte> data) => data.CopyTo(_ram.AsSpan((int)address));

    static void CheckRange(uint start, uint length)
    {
        if ((start & (PageSize - 1)) != 0 || (length & (PageSize - 1)) != 0)
            throw new ArgumentException("El rango debe estar alineado a 4 KB.");
    }
}
