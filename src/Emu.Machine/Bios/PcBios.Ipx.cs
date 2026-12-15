using Emu.Machine.Network;

namespace Emu.Machine.Bios;

/// <summary>
/// Controlador IPX residente, como el IPX.COM de Novell pero en la ROM: los juegos lo encuentran con INT 2Fh AX=7A00h (o
/// llaman a INT 7Ah) y mandan y reciben paquetes con bloques ECB. Los avisos de fin (ESR) se hacen desde una interrupción
/// de hardware, que es como los espera un programa.
/// </summary>
public sealed partial class PcBios
{
    const double IpxPollMs = 1;
    const int EcbEsr = 4, EcbInUse = 8, EcbCompletion = 9, EcbSocket = 10, EcbImmediate = 28, EcbFragments = 34;
    const byte IpxOk = 0x00, IpxFailed = 0xFF, IpxCancelled = 0xFC, IpxOverflow = 0xFD, IpxSocketFull = 0xFE, IpxCannotCancel = 0xF9;
    const byte InUseListening = 0xFE, InUseWaiting = 0xFD, InUsePending = 0xFA;
    const int IpxMaxPacket = 1500, IpxMaxSockets = 150;

    /// <summary>ECB en manos del controlador.</summary>
    sealed class IpxRequest
    {
        public ushort Segment, Offset, Socket;
        public double DueMs;     // solo en los avisos programados
        public byte Completion;
        public bool IsEvent;
        public uint Address => Linear(Segment, Offset);
    }

    readonly List<ushort> _ipxSockets = [];
    readonly List<IpxRequest> _ipxListening = [], _ipxEvents = [];
    readonly Queue<IpxRequest> _ipxFinished = new(); // a falta de llamar a su ESR
    ushort _ipxEntry, _ipxEsrPointer;
    ushort _ipxNextSocket;
    int _ipxIrq;

    void BuildIpx()
    {
        if (_m.Ipx is null) return;
        ushort service = Register(IpxService);
        _ipxEntry = Emit([.. Trap(service), 0xCB]);      // RETF
        _vectors[0x7A] = Emit([.. Trap(service), 0xCF]); // IRET

        var o = _m.Options;
        _ipxIrq = new[] { 11, 10, 15, 5 }.First(irq => !(o.SoundBlaster && o.BlasterIrq == irq) && !(o.Gus && o.GusIrq == irq));
        bool slave = _ipxIrq >= 8;
        _ipxEsrPointer = Emit([0, 0, 0, 0]);
        byte[] loop =
        [
            .. Trap(Register(IpxNextEsr)),  // ES:SI = ECB, AL = motivo; ZF=1 si no queda ninguno
            0x74, 0x07,                     // jz fin
            0x2E, 0xFF, 0x1E, (byte)_ipxEsrPointer, (byte)(_ipxEsrPointer >> 8), // call far [cs:puntero]
            0xEB, 0xF3,                     // jmp bucle
        ];
        byte[] eoi = slave ? [0xB0, 0x20, 0xE6, 0xA0, 0xE6, 0x20] : [0xB0, 0x20, 0xE6, 0x20];
        _vectors[(byte)(slave ? 0x70 + _ipxIrq - 8 : 0x08 + _ipxIrq)] = Emit(
        [
            0x50, 0x53, 0x51, 0x52, 0x56, 0x57, 0x55, 0x1E, 0x06, // push ax,bx,cx,dx,si,di,bp,ds,es
            .. loop,
            0xFA,                           // cli: la ESR puede haberlas activado
            .. eoi,
            0x07, 0x1F, 0x5D, 0x5F, 0x5E, 0x5A, 0x59, 0x5B, 0x58, // pop
            0xCF,
        ]);
    }

    void ResetIpx()
    {
        _ipxSockets.Clear();
        _ipxListening.Clear();
        _ipxEvents.Clear();
        _ipxFinished.Clear();
        _ipxNextSocket = 0x4000;
    }

    /// <summary>Sondeo de la red (cada milisegundo emulado). Lo arranca la máquina si tiene tarjeta IPX.</summary>
    public void StartIpxPolling() => _m.Scheduler.Schedule(_m.Scheduler.MsToTicks(IpxPollMs), () =>
    {
        IpxPoll();
        StartIpxPolling();
    });

    void IpxPoll()
    {
        while (_m.Ipx!.Receive() is { } packet) IpxReceive(packet);
        double now = _m.Scheduler.NowMs;
        for (int i = 0; i < _ipxEvents.Count; i++)
        {
            if (_ipxEvents[i].DueMs > now) continue;
            var request = _ipxEvents[i];
            _ipxEvents.RemoveAt(i--);
            IpxFinish(request, IpxOk);
        }
        if (_ipxFinished.Count > 0) _m.Pic.RaiseIrq(_ipxIrq);
    }

    /// <summary>INT 2Fh AH=7Ah: AL=0 pregunta por el controlador.</summary>
    int? IpxInstallCheck()
    {
        if (_m.Ipx is null || Cpu.AL != 0) return null;
        Cpu.AL = 0xFF;
        Cpu.ES = RomSeg;
        Cpu.DI = _ipxEntry;
        return 0;
    }

    static ushort Swap(ushort value) => (ushort)(value << 8 | value >> 8);

    void IpxService()
    {
        uint address = Linear(Cpu.ES, Cpu.SI);
        switch (Cpu.BX)
        {
            case 0x00: // abrir un socket (DX, en orden de red; 0: uno libre)
            {
                ushort socket = Swap(Cpu.DX);
                if (socket == 0)
                {
                    while (_ipxSockets.Contains(_ipxNextSocket)) _ipxNextSocket = IpxFollowing(_ipxNextSocket);
                    socket = _ipxNextSocket;
                    _ipxNextSocket = IpxFollowing(_ipxNextSocket);
                }
                else if (_ipxSockets.Contains(socket)) { Cpu.AL = IpxFailed; break; }
                if (_ipxSockets.Count >= IpxMaxSockets) { Cpu.AL = IpxSocketFull; break; }
                _ipxSockets.Add(socket);
                Cpu.DX = Swap(socket);
                Cpu.AL = IpxOk;
                IpxEnableIrq();
                break;
            }
            case 0x01: // cerrar: se cancela lo que estuviera esperando
            {
                ushort socket = Swap(Cpu.DX);
                _ipxSockets.Remove(socket);
                foreach (var list in new[] { _ipxListening, _ipxEvents })
                {
                    foreach (var r in list.Where(r => r.Socket == socket)) IpxRelease(r, IpxCancelled);
                    list.RemoveAll(r => r.Socket == socket);
                }
                // Tampoco se llama ya a las ESR pendientes: el programa puede haber liberado su memoria
                for (int i = _ipxFinished.Count; i > 0; i--)
                {
                    var r = _ipxFinished.Dequeue();
                    if (r.Socket == socket) IpxRelease(r, IpxCancelled);
                    else _ipxFinished.Enqueue(r);
                }
                break;
            }
            case 0x02: // camino hasta ES:SI: en una red sola, el propio nodo
                for (uint i = 0; i < 6; i++) Mem.Write8(Linear(Cpu.ES, Cpu.DI) + i, Mem.Read8(address + 4 + i));
                Cpu.CX = 1; // tics que tarda
                Cpu.AL = IpxOk;
                break;
            case 0x03: IpxSend(address); break;
            case 0x04: // escuchar
            {
                var request = NewIpxRequest();
                if (!_ipxSockets.Contains(request.Socket))
                {
                    IpxRelease(request, IpxFailed);
                    Cpu.AL = IpxFailed;
                    break;
                }
                Mem.Write8(address + EcbInUse, InUseListening);
                _ipxListening.Add(request);
                Cpu.AL = IpxOk;
                break;
            }
            case 0x05: case 0x07: // avisar dentro de AX tics
            {
                _ipxEvents.RemoveAll(r => r.Address == address); // volver a programarlo lo cambia
                var request = NewIpxRequest();
                request.IsEvent = true;
                request.DueMs = _m.Scheduler.NowMs + Cpu.AX * 54.925;
                Mem.Write8(address + EcbInUse, InUseWaiting);
                _ipxEvents.Add(request);
                IpxEnableIrq();
                break;
            }
            case 0x06: // cancelar
                if ((_ipxListening.Find(r => r.Address == address) ?? _ipxEvents.Find(r => r.Address == address)) is { } cancelled)
                {
                    _ipxListening.Remove(cancelled);
                    _ipxEvents.Remove(cancelled);
                    IpxRelease(cancelled, IpxCancelled);
                    Cpu.AL = IpxOk;
                }
                else Cpu.AL = _ipxFinished.Any(r => r.Address == address) ? IpxCannotCancel : IpxFailed;
                break;
            case 0x08: Cpu.AX = Bda16(0x6C); break; // marca de tiempo, en tics
            case 0x09: // nuestra dirección: red 0 y el nodo
                Mem.Write32(address, 0);
                WriteBlock(address + 4, _m.Ipx!.Node);
                break;
            case 0x0A: IpxPoll(); break; // el programa no tiene nada que hacer
            case 0x10: Cpu.AL = 0; break; // SPX: no está
            case 0x1A: Cpu.AX = IpxMaxPacket; Cpu.CX = 0; break;
        }
    }

    static ushort IpxFollowing(ushort socket) => socket >= 0x7FFF ? (ushort)0x4000 : (ushort)(socket + 1);

    IpxRequest NewIpxRequest()
    {
        uint address = Linear(Cpu.ES, Cpu.SI);
        return new IpxRequest { Segment = Cpu.ES, Offset = Cpu.SI, Socket = Swap(Mem.Read16(address + EcbSocket)) };
    }

    void IpxEnableIrq()
    {
        var io = _m.Io;
        if (_ipxIrq >= 8)
        {
            io.Out8(0xA1, (byte)(io.In8(0xA1) & ~(1 << (_ipxIrq - 8))));
            io.Out8(0x21, (byte)(io.In8(0x21) & ~0x04));
        }
        else io.Out8(0x21, (byte)(io.In8(0x21) & ~(1 << _ipxIrq)));
    }

    /// <summary>Devuelve el ECB al programa, sin avisar.</summary>
    void IpxRelease(IpxRequest request, byte completion)
    {
        Mem.Write8(request.Address + EcbCompletion, completion);
        Mem.Write8(request.Address + EcbInUse, 0);
    }

    /// <summary>Operación terminada: si el ECB tiene ESR se le devuelve al llamarla; si no, ya.</summary>
    void IpxFinish(IpxRequest request, byte completion)
    {
        if (Mem.Read32(request.Address + EcbEsr) == 0)
        {
            IpxRelease(request, completion);
            return;
        }
        request.Completion = completion;
        Mem.Write8(request.Address + EcbInUse, InUsePending);
        _ipxFinished.Enqueue(request);
        _m.Pic.RaiseIrq(_ipxIrq);
    }

    /// <summary>Dentro de la interrupción: prepara la llamada a la siguiente ESR.</summary>
    void IpxNextEsr()
    {
        bool any = _ipxFinished.TryDequeue(out var request);
        Cpu.SetFlag(Emu.Core.X86.Cpu.ZF, !any);
        if (!any) return;
        uint esr = Mem.Read32(request!.Address + EcbEsr);
        IpxRelease(request, request.Completion);
        _m.Memory.Load(RomBase + _ipxEsrPointer, BitConverter.GetBytes(esr));
        Cpu.ES = request.Segment;
        Cpu.SI = request.Offset;
        Cpu.AL = request.IsEvent ? (byte)0x00 : (byte)0xFF;
    }

    IEnumerable<(uint Address, int Length)> IpxFragments(uint ecb)
    {
        int count = Mem.Read16(ecb + EcbFragments);
        for (uint i = 0; i < count && i < 64; i++)
        {
            uint f = ecb + EcbFragments + 2 + i * 6;
            yield return (Far(f), Mem.Read16(f + 4));
        }
    }

    void IpxSend(uint address)
    {
        var request = NewIpxRequest();
        IpxEnableIrq();
        var packet = new List<byte>();
        foreach (var (at, length) in IpxFragments(address))
            for (uint i = 0; i < length && packet.Count <= IpxMaxPacket; i++) packet.Add(Mem.Read8(at + i));
        if (packet.Count is < IpxPacket.HeaderSize or > IpxMaxPacket)
        {
            IpxFinish(request, IpxOverflow);
            return;
        }
        var data = packet.ToArray();
        data[0] = data[1] = 0xFF;
        data[2] = (byte)(data.Length >> 8);
        data[3] = (byte)data.Length;
        data[4] = 0;
        data.AsSpan(18, 4).Clear(); // red de origen
        _m.Ipx!.Node.CopyTo(data, IpxPacket.SourceNode);
        data[IpxPacket.SourceSocket] = (byte)(request.Socket >> 8);
        data[IpxPacket.SourceSocket + 1] = (byte)request.Socket;
        // La cabecera completa también la ve el programa (en su primer fragmento)
        var (header, headerLength) = IpxFragments(address).First();
        WriteBlock(header, data.AsSpan(0, Math.Min(headerLength, IpxPacket.HeaderSize)));

        var destination = data.AsSpan(IpxPacket.DestinationNode, 6);
        bool toUs = destination.SequenceEqual(_m.Ipx.Node);
        if (!toUs) _m.Ipx.Send(data);
        IpxFinish(request, IpxOk);
        if (toUs || IpxPacket.IsBroadcast(destination)) IpxReceive(data); // los envíos a todos también llegan a quien los hace
    }

    /// <summary>Entrega un paquete al primer ECB que escuche en su socket; si no hay ninguno, se pierde.</summary>
    void IpxReceive(ReadOnlySpan<byte> packet)
    {
        int socket = packet[IpxPacket.DestinationSocket] << 8 | packet[IpxPacket.DestinationSocket + 1];
        int index = _ipxListening.FindIndex(r => r.Socket == socket);
        if (index < 0) return;
        var request = _ipxListening[index];
        _ipxListening.RemoveAt(index);

        uint ecb = request.Address;
        int at = 0;
        foreach (var (address, length) in IpxFragments(ecb))
        {
            int count = Math.Min(length, packet.Length - at);
            WriteBlock(address, packet.Slice(at, count));
            at += count;
        }
        WriteBlock(ecb + EcbImmediate, packet.Slice(IpxPacket.SourceNode, 6));
        IpxFinish(request, at < packet.Length ? IpxOverflow : IpxOk);
    }
}
