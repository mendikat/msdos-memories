using Emu.Core.Bus;

namespace Emu.Hardware;

/// <summary>
/// B0000h-BFFFFh de una EGA/VGA: solo responde la parte que elige el mapa de memoria del registro 6 de gráficos
/// (bits 2-3: 00 = A0000h-BFFFFh, 01 = A0000h-AFFFFh, 10 = B0000h-B7FFFh, 11 = B8000h-BFFFFh). Lo demás es bus abierto
/// (se lee FFh). El contenido sigue en la RAM normal, donde lo leen el BIOS y el renderizador del modo texto.
/// Importa a quien sondea la zona: *vddvga de Windows 3.x escribe en B0000h con el mapa en B8000h para saber si hay
/// además un adaptador monocromo, y si lo que escribe se puede leer da la inicialización del vídeo por fallida.
/// </summary>
public sealed class VgaTextWindow(VgaDevice vga, byte[] ram) : IMemoryDevice
{
    bool Decoded(uint address) => ((vga.Graphics[6] >> 2) & 3) switch
    {
        0 => true,
        2 => address < 0xB8000,
        3 => address >= 0xB8000,
        _ => false,
    };

    public byte Read(uint address) => Decoded(address) ? ram[address] : (byte)0xFF;

    public void Write(uint address, byte value)
    {
        if (Decoded(address)) ram[address] = value;
    }
}
