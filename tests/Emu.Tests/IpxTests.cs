using System.Net;
using System.Net.Sockets;
using Emu.Core.X86;
using Emu.Machine;
using Emu.Machine.Network;
using Emu.Machine.Snapshots;
using static Emu.Tests.TestPrograms;

namespace Emu.Tests;

/// <summary>Red IPX: el controlador (INT 7Ah), los ECB y el transporte por UDP entre dos máquinas.</summary>
public class IpxTests
{
    const uint Ecb = 0x20000, Header = 0x20100, Data = 0x20200, Esr = 0x20300;
    const ushort Socket = 0x5100;

    static PcMachine NewMachine(IpxOptions options)
    {
        var m = new PcMachine(new MachineOptions { Cpu = CpuModel.I80386, CyclesPerMs = 5_000, Ipx = options });
        m.Run(m.Scheduler.MsToTicks(300));
        return m;
    }

    static void Pump(Func<bool> done, params PcMachine[] machines)
    {
        for (int i = 0; i < 1000 && !done(); i++)
        {
            foreach (var m in machines) m.Run(m.Scheduler.MsToTicks(5));
            Thread.Sleep(2);
        }
        Assert.True(done(), "No ha llegado");
    }

    static (PcMachine Host, PcMachine Guest) Connected()
    {
        var host = NewMachine(new IpxOptions(Server: true, Port: 0));
        Pump(() => host.Ipx!.IsConnected, host);
        var guest = NewMachine(new IpxOptions(Server: false, "127.0.0.1", host.Ipx!.ServerPort));
        Pump(() => guest.Ipx!.IsConnected, host, guest);
        return (host, guest);
    }

    /// <summary>Llama a INT 7Ah con ES:SI en el segmento 2000h y se queda esperando interrupciones.</summary>
    static void Ipx(PcMachine m, int function, int ax = 0, int dx = 0, int si = 0)
    {
        Load(m,
            0xB8, 0x00, 0x20, 0x8E, 0xC0,                        // es = 2000h
            0xB8, (byte)ax, (byte)(ax >> 8), 0xBA, (byte)dx, (byte)(dx >> 8),
            0xBE, (byte)si, (byte)(si >> 8), 0xBB, (byte)function, 0x00,
            0xCD, 0x7A, 0xA3, 0x00, 0x06, 0x89, 0x16, 0x02, 0x06, // int 7Ah; AX y DX en 0600h
            0xC6, 0x06, 0x04, 0x06, 0x01,                        // [0604h] = 1: ha vuelto
            0xFB, 0xF4, 0xEB, 0xFD);                             // sti; hlt; jmp hlt
        m.Memory.Write8(0x604, 0);
        for (int i = 0; i < 100 && m.Memory.Read8(0x604) == 0; i++) m.Run(m.Scheduler.MsToTicks(1));
        Assert.Equal(1, m.Memory.Read8(0x604));
    }

    static byte[] Bytes(PcMachine m, uint at, int count) => [.. Enumerable.Range(0, count).Select(i => m.Memory.Read8(at + (uint)i))];

    /// <summary>ECB con dos fragmentos (cabecera y 16 bytes de datos) y una ESR que cuenta en 2000:0380.</summary>
    static void PrepareEcb(PcMachine m, byte[] destination, string text)
    {
        var mem = m.Memory;
        for (uint i = 0; i < 0x400; i++) mem.Write8(Ecb + i, 0);
        mem.Write32(Ecb + 4, 0x2000_0300);
        mem.Write8(Ecb + 10, Socket >> 8);
        mem.Write8(Ecb + 11, Socket & 0xFF);
        mem.Write16(Ecb + 34, 2);
        mem.Write32(Ecb + 36, 0x2000_0100); mem.Write16(Ecb + 40, 30);
        mem.Write32(Ecb + 42, 0x2000_0200); mem.Write16(Ecb + 46, 16);
        for (uint i = 0; i < 6; i++) mem.Write8(Header + 10 + i, destination[i]);
        mem.Write8(Header + 16, Socket >> 8);
        mem.Write8(Header + 17, Socket & 0xFF);
        for (int i = 0; i < text.Length; i++) mem.Write8(Data + (uint)i, (byte)text[i]);
        // inc byte es:[0380h] / mov es:[0381h],al / retf
        byte[] esr = [0x26, 0xFE, 0x06, 0x80, 0x03, 0x26, 0xA2, 0x81, 0x03, 0xCB];
        for (int i = 0; i < esr.Length; i++) mem.Write8(Esr + (uint)i, esr[i]);
    }

    static readonly byte[] Broadcast = [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
    static ushort Dx(ushort socket) => (ushort)(socket << 8 | socket >> 8);

    [Fact]
    public void Packets_TravelBetweenTwoMachines()
    {
        var (host, guest) = Connected();
        using (host)
        using (guest)
        {
            Assert.NotEqual(host.Ipx!.Node, guest.Ipx!.Node);
            foreach (var m in new[] { host, guest })
            {
                Ipx(m, 0x00, dx: Dx(Socket));
                Assert.Equal(0, m.Memory.Read8(0x600));
                Assert.Equal(Dx(Socket), m.Memory.Read16(0x602));
            }
            Ipx(host, 0x00, dx: Dx(Socket));
            Assert.Equal(0xFF, host.Memory.Read8(0x600)); // ya estaba abierto

            // El invitado escucha y el que ha creado la partida manda a todos
            PrepareEcb(guest, Broadcast, "");
            Ipx(guest, 0x04);
            Assert.Equal(0xFE, guest.Memory.Read8(Ecb + 8));
            PrepareEcb(host, Broadcast, "HOLA");
            Ipx(host, 0x03);
            Pump(() => guest.Memory.Read8(0x20380) == 1 && host.Memory.Read8(0x20380) == 1, host, guest); // las dos ESR
            Assert.Equal((0, 0), (guest.Memory.Read8(Ecb + 8), guest.Memory.Read8(Ecb + 9)));
            Assert.Equal(0xFF, guest.Memory.Read8(0x20381));
            Assert.Equal("HOLA"u8.ToArray(), Bytes(guest, Data, 4));
            Assert.Equal(host.Ipx.Node, Bytes(guest, Header + 22, 6));
            Assert.Equal(host.Ipx.Node, Bytes(guest, Ecb + 28, 6));
            Assert.Equal([0xFF, 0xFF, 0, 46], Bytes(guest, Header, 4));

            // Respuesta directa a su nodo
            PrepareEcb(host, Broadcast, "");
            Ipx(host, 0x04);
            PrepareEcb(guest, host.Ipx.Node, "QUE TAL");
            Ipx(guest, 0x03);
            Pump(() => host.Memory.Read8(0x20380) == 1, host, guest);
            Assert.Equal("QUE TAL"u8.ToArray(), Bytes(host, Data, 7));
            Assert.Equal(guest.Ipx.Node, Bytes(host, Header + 22, 6));
        }
    }

    [Fact]
    public void Driver_AddressEventsAndCancel()
    {
        using var m = NewMachine(new IpxOptions(Server: true, Port: 0));
        Pump(() => m.Ipx!.IsConnected, m);
        Ipx(m, 0x09, si: 0x500);
        Assert.Equal([0, 0, 0, 0, .. m.Ipx!.Node], Bytes(m, 0x20500, 10));

        Ipx(m, 0x00); // socket libre
        Assert.Equal(0x40, m.Memory.Read8(0x602));

        // Aviso a los 4 tics (unos 220 ms)
        PrepareEcb(m, Broadcast, "");
        Ipx(m, 0x05, ax: 4);
        m.Run(m.Scheduler.MsToTicks(150));
        Assert.Equal(0, m.Memory.Read8(0x20380));
        m.Run(m.Scheduler.MsToTicks(100));
        Assert.Equal((1, 0), (m.Memory.Read8(0x20380), m.Memory.Read8(0x20381)));

        Ipx(m, 0x04); // escuchar en un socket que no está abierto
        Assert.Equal(0xFF, m.Memory.Read8(0x600));
        Ipx(m, 0x00, dx: Dx(Socket));
        Ipx(m, 0x04);
        Ipx(m, 0x06);
        Assert.Equal((0, 0, 0xFC), (m.Memory.Read8(0x600), m.Memory.Read8(Ecb + 8), m.Memory.Read8(Ecb + 9)));
        Ipx(m, 0x04);
        Ipx(m, 0x01, dx: Dx(Socket)); // cerrar cancela lo pendiente
        Assert.Equal((0, 0xFC), (m.Memory.Read8(Ecb + 8), m.Memory.Read8(Ecb + 9)));

        // Enviar y cerrar con las interrupciones cortadas: después ya no se llama a la ESR
        Ipx(m, 0x00, dx: Dx(Socket));
        PrepareEcb(m, Broadcast, "X");
        Load(m,
            0xFA, 0xB8, 0x00, 0x20, 0x8E, 0xC0, 0xBE, 0x00, 0x00,          // cli; es:si = 2000:0000
            0xBB, 0x03, 0x00, 0xCD, 0x7A,                                  // enviar
            0xBA, (byte)(Socket >> 8), Socket & 0xFF, 0xBB, 0x01, 0x00, 0xCD, 0x7A, // cerrar
            0xFB, 0xF4, 0xEB, 0xFD);
        m.Run(m.Scheduler.MsToTicks(50));
        Assert.Equal((0, 0xFC, 0), (m.Memory.Read8(Ecb + 8), m.Memory.Read8(Ecb + 9), m.Memory.Read8(0x20380)));
    }

    /// <summary>Alta y reparto con el mismo protocolo que un DOSBox.</summary>
    [Fact]
    public void Server_SpeaksTheIpxnetProtocol()
    {
        using var server = new IpxServer(0);
        using var a = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var b = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var to = new IPEndPoint(IPAddress.Loopback, server.Port);
        byte[] Receive(UdpClient client)
        {
            client.Client.ReceiveTimeout = 3000;
            IPEndPoint? from = null;
            return client.Receive(ref from);
        }
        var register = new byte[30];
        register[0] = register[1] = 0xFF; register[3] = 30; register[17] = 2; register[29] = 2;
        foreach (var client in new[] { a, b })
        {
            client.Send(register, to);
            var answer = Receive(client);
            int port = ((IPEndPoint)client.Client.LocalEndPoint!).Port;
            Assert.Equal([127, 0, 0, 1, (byte)(port >> 8), (byte)port], answer[10..16]);
        }
        Assert.Equal(2, server.Clients);
        var packet = new byte[40];
        packet.AsSpan(10, 6).Fill(0xFF);
        packet[16] = 0x51;
        packet[39] = 7;
        a.Send(packet, to);
        Assert.Equal(packet, Receive(b));
        Assert.Equal(0, a.Available); // no vuelve a quien lo manda
        a.Send([1, 2, 3], to);        // basura: se ignora
        b.Send(packet, to);
        Assert.Equal(packet, Receive(a));
    }

    [Fact]
    public void Snapshot_ReconnectsWithTheSameAddress()
    {
        using var server = new IpxServer(0);
        var m = NewMachine(new IpxOptions(Server: false, "127.0.0.1", server.Port));
        Pump(() => m.Ipx!.IsConnected, m);
        var node = m.Ipx!.Node;
        using var stream = new MemoryStream();
        MachineSnapshot.Save(m, new SnapshotInfo(), stream);
        m.Dispose();
        stream.Position = 0;
        using var copy = MachineSnapshot.Load(stream, _ => throw new InvalidOperationException()).Machine;
        Assert.False(copy.Ipx!.IsConnected);
        Pump(() => copy.Ipx.IsConnected, copy);
        Assert.Equal(node, copy.Ipx.Node);
    }

    [SkippableImageFact("hd622.img")]
    public void Dos_FindsTheDriverThroughInt2F()
    {
        using var m = MachineTests.Boot("hd622.img", CpuModel.I80386, autoexec: "@ECHO OFF\r\nPROMPT $p$g\r\nPATH C:\\DOS\r\n", ipx: new IpxOptions(true, Port: 0));
        Assert.True(MachineTests.RunUntil(m, @"C:\>", 40));
        m.Run(m.Scheduler.MsToTicks(3000));
        Load(m,
            0xB8, 0x00, 0x7A, 0xCD, 0x2F, 0xA3, 0x00, 0x05, // int 2Fh AX=7A00h
            0x89, 0x3E, 0x02, 0x05, 0x8C, 0x06, 0x04, 0x05, // [0502h] = ES:DI
            0xBB, 0x10, 0x00, 0xB0, 0x55, 0xFF, 0x1E, 0x02, 0x05, // ¿SPX? por la entrada lejana
            0xA2, 0x06, 0x05);
        Assert.True(RunUntilFinished(m));
        Assert.Equal(0xFF, m.Memory.Read8(0x500));
        Assert.Equal(0xF000, m.Memory.Read16(0x504));
        Assert.Equal(0, m.Memory.Read8(0x506));
    }
}
