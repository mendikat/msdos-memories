using Emu.Core.X86;
namespace Emu.Machine.Bios;

/// <summary>
/// Gancho de INT 2Fh para el redirector de unidades del anfitrión, MSCDEX e IPX. El stub en ROM es:
/// <code>FE 38 id ; JMP FAR [CS:anterior] ; IRET</code>. Si el redirector atiende la llamada, el código C#
/// salta directamente al IRET; si no, se encadena al manejador anterior (el de DOS u otro TSR).
/// </summary>
public sealed partial class PcBios
{
    ushort _int2fOldVector;   // 4 bytes en la ROM con el vector anterior
    ushort _int2fHook;
    ushort _int2fIret;
    bool _int2fHooked;
    int _pollTicks;

    void BuildNetworkHook()
    {
        _int2fOldVector = Emit([0, 0, 0, 0]);
        ushort callback = Register(Int2F);
        _int2fHook = Emit([.. Trap(callback), 0x2E, 0xFF, 0x2E, (byte)_int2fOldVector, (byte)(_int2fOldVector >> 8), 0xCF]);
        _int2fIret = (ushort)(_int2fHook + 4 + 5);
    }

    void Int2F()
    {
        if (_m.Redirector is null) return; // continúa con el JMP al manejador anterior
        int? result = Cpu.AH switch
        {
            0x11 => _m.Redirector.Handle(),
            0x15 => CdRomFunction(), // MSCDEX
            0x7A => IpxInstallCheck(),
            _ => null,
        };
        if (result is not { } error) return;

        SetCallerFlag(Cpu.CF, error != 0);
        if (error != 0) Cpu.AX = (ushort)error;
        Cpu.IP = _int2fIret;
    }

    /// <summary>Cada segundo (18 tics) comprueba si DOS está listo para instalar las unidades del anfitrión.</summary>
    void PollRedirector()
    {
        var redirector = _m.Redirector;
        if (redirector is null || !(redirector.HasDrives || _m.Ipx != null) || ++_pollTicks < 18) return;
        _pollTicks = 0;
        if (!redirector.Poll(evenWithoutDrives: _m.Ipx != null) || _int2fHooked) return;

        // Encadena: guarda el vector actual (el de DOS u otro TSR) y apunta INT 2Fh al stub
        ushort oldOffset = Mem.Read16(0x2F * 4), oldSegment = Mem.Read16(0x2F * 4 + 2);
        _m.Memory.Load(RomBase + _int2fOldVector, [(byte)oldOffset, (byte)(oldOffset >> 8), (byte)oldSegment, (byte)(oldSegment >> 8)]);
        SetVector(0x2F, RomSeg, _int2fHook);
        _int2fHooked = true;
    }

    void ResetNetwork()
    {
        _int2fHooked = false;
        _pollTicks = 0;
        _m.Redirector?.Reset();
    }
}
