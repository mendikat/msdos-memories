using System.Net;
using System.Net.Sockets;
using System.Text;
using Emu.Core.Timing;
using Emu.Hardware;
using Emu.Hardware.Audio;
using Emu.Hardware.Serial;
using Emu.Machine;
using Emu.Machine.Input;
using Emu.Machine.Printing;
using Emu.Machine.Serial;
using Emu.Machine.Snapshots;
using static Emu.Tests.TestPrograms;

namespace Emu.Tests;

/// <summary>Puerto de juegos, puertos serie (UART, ratón, módem, null-modem) y puerto paralelo.</summary>
public class PortsTests
{
    static void Advance(Scheduler scheduler, double ms)
    {
        long end = scheduler.Now + scheduler.MsToTicks(ms);
        while (scheduler.Now < end)
        {
            scheduler.Now = Math.Min(end, scheduler.NextEventTime);
            scheduler.RunDue();
        }
    }

    #region Puerto de juegos

    [Fact]
    public void GamePort_PulseLengthFollowsTheStick_AndButtonsAreActiveLow()
    {
        double now = 0;
        var port = new GamePort(() => now);
        port.SetStick(0, true, -1, 1);
        port.SetButtons(0b0001);

        Assert.Equal(0xE0, port.In8(GamePort.Port)); // antes del primer disparo los ejes están a 0; botón A1 pulsado
        port.Out8(GamePort.Port, 0);
        Assert.Equal(0x0F, port.In8(GamePort.Port) & 0x0F);

        // Eje X a la izquierda: pulso casi nulo; eje Y abajo: el más largo
        Assert.True(port.PulseMs(0) < 0.05);
        Assert.True(port.PulseMs(1) > 1.0);
        now = 0.1;
        int bits = port.In8(GamePort.Port) & 0x0F;
        Assert.Equal(0, bits & 1);     // X ya terminó
        Assert.Equal(2, bits & 2);     // Y sigue
        Assert.Equal(0b1100, bits & 0b1100); // joystick B desconectado: no termina nunca
        now = 2;
        Assert.Equal(0b1100, port.In8(GamePort.Port) & 0x0F);
    }

    #endregion

    #region UART

    sealed class FakePeer : ISerialPeer
    {
        public readonly Queue<byte> ToPc = new();
        public readonly List<byte> FromPc = [];
        public bool Dtr, Rts;
        public byte ModemStatus => 0x30;
        public void Transmit(byte value) => FromPc.Add(value);
        public void SetModemControl(bool dtr, bool rts) { Dtr = dtr; Rts = rts; }
        public bool TryReceive(out byte value) => ToPc.TryDequeue(out value);
    }

    static Uart16550 NewUart(Scheduler scheduler, Action raise, Action lower)
    {
        var uart = new Uart16550(0x3F8, 4, scheduler, raise, lower);
        uart.Out8(0x3FB, 0x80); // DLAB
        uart.Out8(0x3F8, 1);    // 115200 bit/s
        uart.Out8(0x3F9, 0);
        uart.Out8(0x3FB, 0x03); // 8N1
        return uart;
    }

    [Fact]
    public void Uart_Loopback_ReceivesWhatItSends_WithIrqThroughOut2()
    {
        var scheduler = new Scheduler(ticksPerMs: 1000);
        int raised = 0;
        var uart = NewUart(scheduler, () => raised++, () => { });
        Assert.Equal(115200, uart.BitsPerSecond, 1);
        uart.Out8(0x3F9, 0x01); // IER: dato recibido
        uart.Out8(0x3FC, 0x10); // bucle sin OUT2: no hay interrupción
        uart.Out8(0x3F8, (byte)'A');
        Advance(scheduler, 1);
        Assert.Equal(1, uart.In8(0x3FD) & 1);
        Assert.Equal(0, raised);
        Assert.Equal((byte)'A', uart.In8(0x3F8));
        Assert.Equal(0, uart.In8(0x3FD) & 1);

        uart.Out8(0x3FC, 0x18); // bucle con OUT2
        uart.Out8(0x3F8, (byte)'B');
        Advance(scheduler, 1);
        Assert.True(raised > 0);
        Assert.Equal(0x04, uart.In8(0x3FA) & 0x0F); // IIR: dato recibido
        Assert.Equal((byte)'B', uart.In8(0x3F8));
        Assert.Equal(0x60, uart.In8(0x3FD) & 0x60); // transmisor vacío
    }

    [Fact]
    public void Uart_Peer_GetsTransmittedBytes_AndDeliversToTheFifo()
    {
        var scheduler = new Scheduler(ticksPerMs: 1000);
        var uart = NewUart(scheduler, () => { }, () => { });
        var peer = new FakePeer();
        uart.Peer = peer;
        uart.Out8(0x3FA, 0x07); // FIFO activada y vaciada
        uart.Out8(0x3FC, 0x0B); // DTR, RTS, OUT2
        Assert.True(peer.Dtr && peer.Rts);
        Assert.Equal(0x30, uart.In8(0x3FE) & 0x30); // CTS y DSR del otro extremo

        foreach (byte b in "hola"u8) uart.Out8(0x3F8, b);
        foreach (byte b in "adios"u8) peer.ToPc.Enqueue(b);
        Advance(scheduler, 5);
        Assert.Equal("hola"u8.ToArray(), peer.FromPc);
        var received = new List<byte>();
        while ((uart.In8(0x3FD) & 1) != 0) received.Add(uart.In8(0x3F8));
        Assert.Equal("adios", Encoding.ASCII.GetString([.. received]));
        Assert.Equal(0xC0, uart.In8(0x3FA) & 0xC0); // IIR: FIFO activa
    }

    #endregion

    #region Ratón serie

    [Fact]
    public void SerialMouse_IdentifiesWithM_AndSendsMicrosoftPackets()
    {
        var host = new HostMouse();
        var mouse = new SerialMouse(host);
        Assert.False(mouse.TryReceive(out _)); // sin alimentación no dice nada
        mouse.SetModemControl(dtr: true, rts: true);
        Assert.True(mouse.TryReceive(out byte id));
        Assert.Equal((byte)'M', id);
        Assert.False(mouse.TryReceive(out _));

        host.MoveTo(0.5 + 10 / 640.0, 0.5 - 5 / 480.0); // 10 a la derecha, 5 arriba
        host.SetButton(HostMouse.Left, true);
        var packet = new byte[3];
        for (int i = 0; i < 3; i++) Assert.True(mouse.TryReceive(out packet[i]));
        Assert.Equal(0x40, packet[0] & 0x40);           // primer byte del paquete
        Assert.Equal(0x20, packet[0] & 0x30);           // izquierdo pulsado, derecho no
        int dx = (sbyte)(((packet[0] & 0x03) << 6) | packet[1]);
        int dy = (sbyte)(((packet[0] & 0x0C) << 4) | packet[2]);
        Assert.InRange(dx, 9, 10);
        Assert.InRange(dy, -5, -4);
        Assert.True(packet[1] < 0x40 && packet[2] < 0x40);
    }

    #endregion

    #region Módem y null-modem

    static string Drain(ISerialPeer peer)
    {
        var sb = new StringBuilder();
        while (peer.TryReceive(out byte b)) sb.Append((char)b);
        return sb.ToString();
    }

    static void Type(ISerialPeer peer, string text)
    {
        foreach (char c in text) peer.Transmit((byte)c);
    }

    /// <summary>Llama a Poll con tiempo real hasta que se cumple la condición (máximo 5 s).</summary>
    static bool PollUntil(Func<bool> done, params ISerialPeer[] peers)
    {
        var start = DateTime.UtcNow;
        while (DateTime.UtcNow - start < TimeSpan.FromSeconds(5))
        {
            double now = (DateTime.UtcNow - start).TotalMilliseconds + 10_000;
            foreach (var peer in peers) peer.Poll(now);
            if (done()) return true;
            Thread.Sleep(5);
        }
        return false;
    }

    static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Theory]
    [InlineData("bbs.example.com", "bbs.example.com", 23)]
    [InlineData("bbs.example.com:2323", "bbs.example.com", 2323)]
    [InlineData("192168001002", "192.168.1.2", 23)]
    [InlineData("[::1]:99", "::1", 99)]
    public void HayesModem_ParsesDialTargets(string target, string host, int port)
    {
        Assert.Equal((host, port), HayesModem.ParseTarget(target));
    }

    [Fact]
    public void HayesModem_AnswersAtCommands()
    {
        using var modem = new HayesModem(null);
        Type(modem, "AT\r");
        Assert.Equal("AT\r\r\nOK\r\n", Drain(modem));
        Type(modem, "ATE0V0\r");
        Assert.EndsWith("0\r", Drain(modem));
        Type(modem, "ATS0?\r");
        Assert.Contains("000", Drain(modem));
        Type(modem, "ATG\r"); // G no existe
        Assert.Equal("4\r", Drain(modem)); // ERROR en forma numérica
    }

    [Fact]
    public void HayesModem_DialsOverTcp_AndHangsUpWhenDtrDrops()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var modem = new HayesModem(null);
        modem.SetModemControl(dtr: true, rts: true);
        Type(modem, $"ATDT127.0.0.1:{port}\r");
        var output = new StringBuilder();
        Assert.True(PollUntil(() => output.Append(Drain(modem)).ToString().Contains("CONNECT"), modem), output.ToString());
        Assert.True(modem.Connected);
        Assert.Equal(0x80, modem.ModemStatus & 0x80); // portadora

        using var server = listener.AcceptTcpClient();
        listener.Stop();
        var stream = server.GetStream();
        stream.Write("Bienvenido"u8);
        var received = new StringBuilder();
        Assert.True(PollUntil(() => received.Append(Drain(modem)).ToString() == "Bienvenido", modem), received.ToString());

        Type(modem, "dir\r");
        modem.Poll(20_000);
        var buffer = new byte[16];
        stream.ReadTimeout = 5000;
        int read = 0;
        while (read < 4) read += stream.Read(buffer, read, buffer.Length - read);
        Assert.Equal("dir\r", Encoding.ASCII.GetString(buffer, 0, read));

        modem.SetModemControl(dtr: false, rts: true);
        Assert.Contains("NO CARRIER", Drain(modem));
        Assert.False(modem.Connected);
    }

    [Fact]
    public void HayesModem_RingsAndAutoAnswers()
    {
        int port = FreePort();
        using var modem = new HayesModem(port);
        Type(modem, "ATS0=1\r");
        modem.Poll(0);
        Assert.Null(modem.ListenError);
        Drain(modem);
        using var caller = new TcpClient();
        caller.Connect(IPAddress.Loopback, port);
        var output = new StringBuilder();
        Assert.True(PollUntil(() => output.Append(Drain(modem)).ToString().Contains("CONNECT"), modem), output.ToString());
        Assert.Contains("RING", output.ToString());
    }

    [Fact]
    public void NullModem_ConnectsTwoMachines_AndCarriesBytesBothWays()
    {
        int port = FreePort();
        using var server = new NullModemLink(port, null, 0);
        using var client = new NullModemLink(null, "127.0.0.1", port);
        Assert.Equal(0x10, server.ModemStatus);
        Assert.True(PollUntil(() => server.Connected && client.Connected, server, client), server.Problem ?? client.Problem);
        Assert.Equal(0xB0, client.ModemStatus);

        Type(client, "ping");
        Type(server, "pong");
        string atServer = "", atClient = "";
        Assert.True(PollUntil(() => (atServer += Drain(server)) == "ping" & (atClient += Drain(client)) == "pong", server, client));
    }

    #endregion

    #region Puerto paralelo e impresora

    sealed class FakePrinter : IPrinterOutput
    {
        public readonly List<byte> Bytes = [];
        public void Write(byte value) => Bytes.Add(value);
    }

    [Fact]
    public void ParallelPrinter_TakesTheByteOnStrobe()
    {
        var printer = new FakePrinter();
        var lpt = new ParallelPort(ParallelPort.Lpt1, ParallelDevice.Printer, () => { }) { Printer = printer };
        Assert.Equal(0x90, lpt.BiosStatus); // libre y seleccionada
        lpt.Out8(0x378, (byte)'X');
        Assert.Empty(printer.Bytes);
        lpt.Out8(0x37A, 0x0D); // STROBE
        lpt.Out8(0x37A, 0x0C);
        lpt.BiosPrint((byte)'Y');
        Assert.Equal("XY"u8.ToArray(), printer.Bytes);
    }

    [Fact]
    public void Covox_And_DisneySoundSource_ProduceSound()
    {
        var covox = new ParallelPort(ParallelPort.Lpt1, ParallelDevice.Covox, () => { });
        covox.Out8(0x378, 255);
        var buffer = new float[10];
        covox.Render(buffer, 0);
        Assert.True(buffer.All(s => s > 0.45f));

        var disney = new ParallelPort(ParallelPort.Lpt1, ParallelDevice.DisneySoundSource, () => { });
        for (int i = 0; i < 16; i++)
        {
            Assert.Equal(0, disney.In8(0x379) & 0x40);
            disney.Out8(0x378, 255);
            disney.Out8(0x37A, 0x0C); // SELECT IN
            disney.Out8(0x37A, 0x04); // flanco de bajada: a la FIFO
        }
        Assert.Equal(0x40, disney.In8(0x379) & 0x40); // FIFO llena
        buffer = new float[AudioMixer.SampleRate / 1000 * 2]; // 2 ms: 14 muestras a 7 kHz
        disney.Render(buffer, 0);
        Assert.True(buffer[^1] > 0.45f);
        Assert.Equal(0, disney.In8(0x379) & 0x40);
    }

    [Fact]
    public void PrinterText_SkipsEscapeSequences_AndSplitsPages()
    {
        const byte Esc = 0x1B;
        byte[] data =
        [
            Esc, (byte)'@', .. "hola "u8, Esc, (byte)'E', .. "mundo"u8, Esc, (byte)'F', .. "\r\nca"u8, 0xA4, .. "a 2\r\n\f"u8,
            (byte)'p', 0xA0, .. "gina 2"u8, Esc, (byte)'-', 0x01,
        ];
        var pages = PrinterText.Pages(data);
        Assert.Equal(2, pages.Count);
        Assert.Equal("hola mundo", pages[0][0]);
        Assert.Equal("caña 2", pages[0][1]);
        Assert.Equal("página 2", pages[1][0]);
        Assert.Equal(256, PrinterText.Cp437.Length);
        Assert.Equal('ñ', PrinterText.Cp437[0xA4]);
        Assert.Equal('é', PrinterText.Cp437[0x82]);
        Assert.Equal('░', PrinterText.Cp437[0xB0]);
        Assert.Equal('█', PrinterText.Cp437[0xDB]);
        Assert.Equal('■', PrinterText.Cp437[0xFE]);

        var pdf = TextPdf.Create(pages);
        string text = Encoding.Latin1.GetString(pdf);
        Assert.StartsWith("%PDF-", text);
        Assert.Contains("/Count 2", text);
        Assert.Contains("/Courier", text);
        Assert.Contains("%%EOF", text[^8..]);
        // La tabla de referencias apunta a los objetos
        int xref = int.Parse(text[(text.LastIndexOf("startxref", StringComparison.Ordinal) + 9)..].Trim().Split('\n')[0]);
        Assert.StartsWith("xref", text[xref..]);
    }

    [Fact]
    public void PrinterSpool_SavesTheJobAfterIdleTime()
    {
        string folder = Path.Combine(Path.GetTempPath(), "emu-print-" + Guid.NewGuid().ToString("N"));
        try
        {
            var scheduler = new Scheduler(ticksPerMs: 1000);
            var spool = new PrinterSpool(scheduler, folder, PrintFormat.Text);
            string? saved = null;
            spool.JobSaved += path => saved = path;
            foreach (byte b in "Hola\r\n"u8) spool.Write(b);
            Advance(scheduler, PrinterSpool.IdleMs - 100);
            Assert.Null(saved);
            Advance(scheduler, 200);
            Assert.NotNull(saved);
            Assert.EndsWith(".txt", saved);
            Assert.StartsWith("Hola", File.ReadAllText(saved));
            Assert.Equal(0, spool.Pending);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    #endregion

    #region BIOS y máquina

    [Fact]
    public void Bios_ReportsThePorts_AndServesInt14_Int17_Int15Joystick()
    {
        using var m = NewMachine();
        m.GamePort!.SetStick(0, true, 0, 0);
        Load(m,
            0xBA, 0x00, 0x00, 0xB4, 0x03, 0xCD, 0x14, 0xA3, 0x00, 0x08,        // INT 14h AH=3 (COM1)
            0xBA, 0x00, 0x00, 0xB4, 0x02, 0xCD, 0x17, 0xA3, 0x02, 0x08,        // INT 17h AH=2 (LPT1)
            0xB4, 0x84, 0xBA, 0x01, 0x00, 0xCD, 0x15, 0xA3, 0x04, 0x08,        // INT 15h AH=84h DX=1
            0x89, 0x0E, 0x06, 0x08,                                            // mov [0806h],cx
            0xCD, 0x11, 0xA3, 0x08, 0x08);                                     // INT 11h
        Assert.True(RunUntilFinished(m));

        Assert.Equal(0x3F8, m.Memory.Read16(0x400));
        Assert.Equal(0, m.Memory.Read16(0x402)); // COM2 sin instalar por omisión
        Assert.Equal(0x378, m.Memory.Read16(0x408));
        Assert.Equal(0x60, m.Memory.Read16(0x800) >> 8 & 0x60);   // transmisor vacío
        Assert.Equal(0x90, m.Memory.Read16(0x802) >> 8);         // impresora libre
        Assert.InRange(m.Memory.Read16(0x804), 100, 160);        // eje X centrado
        Assert.Equal(0, m.Memory.Read16(0x806));                 // joystick B desconectado
        int equipment = m.Memory.Read16(0x808);
        Assert.Equal(1, equipment >> 9 & 7);
        Assert.Equal(1 << 12, equipment & 1 << 12);
        Assert.Equal(1, equipment >> 14);
    }

    [Fact]
    public void Snapshot_WithModemAndSerialMouse_SavesAndLoads()
    {
        using var m = new PcMachine(new MachineOptions
        {
            CyclesPerMs = 5_000,
            Com1 = new SerialOptions(SerialKind.Mouse),
            Com2 = new SerialOptions(SerialKind.Modem),
            Lpt1 = ParallelDevice.Covox,
        });
        m.Run(m.Scheduler.MsToTicks(300));
        Type(m.SerialPorts[1]!.Peer!, "ATS7=33\r");

        var stream = new MemoryStream();
        MachineSnapshot.Save(m, new SnapshotInfo(), stream);
        stream.Position = 0;
        using var copy = MachineSnapshot.Load(stream, _ => throw new InvalidOperationException()).Machine;
        Assert.IsType<SerialMouse>(copy.SerialPorts[0]!.Peer);
        var modem = Assert.IsType<HayesModem>(copy.SerialPorts[1]!.Peer);
        Drain(modem);
        Type(modem, "ATS7?\r");
        Assert.Contains("033", Drain(modem)); // los registros del módem se guardan con la máquina
        Assert.Equal(ParallelDevice.Covox, copy.Parallel!.Device);
        copy.Run(copy.Scheduler.MsToTicks(100));
    }

    #endregion
}
