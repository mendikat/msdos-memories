using Emu.Core.Bus;

namespace Emu.Tests;

public class MemoryBusTests
{
    [Fact]
    public void Bus20Bits_WrapsAt1MB()
    {
        var mem = new MemoryBus(1024 * 1024, addressBits: 20);
        mem.Write8(0x100005, 0x42); // FFFF:0015 en un 8086
        Assert.Equal(0x42, mem.Read8(0x000005));
    }

    [Fact]
    public void A20Disabled_WrapsOn24BitBus()
    {
        var mem = new MemoryBus(2 * 1024 * 1024, addressBits: 24);
        mem.Write8(0x100000, 0x11);
        Assert.Equal(0x11, mem.Ram[0x100000]);

        mem.A20Enabled = false;
        mem.Write8(0x100001, 0x22);
        Assert.Equal(0x22, mem.Ram[0x000001]);
    }

    [Fact]
    public void ReadOnlyRegion_IgnoresWrites_ButLoadBypassesIt()
    {
        var mem = new MemoryBus(1024 * 1024, addressBits: 20);
        mem.SetReadOnly(0xF0000, 0x10000, true);
        mem.Load(0xFFFF0, [0xEA]);
        mem.Write8(0xFFFF0, 0x00);
        Assert.Equal(0xEA, mem.Read8(0xFFFF0));
    }

    [Fact]
    public void MappedDevice_ReceivesAccesses()
    {
        var mem = new MemoryBus(1024 * 1024, addressBits: 20);
        var dev = new RecordingDevice();
        mem.Map(0xA0000, 0x10000, dev);
        mem.Write8(0xA1234, 7);
        Assert.Equal((0xA1234u, (byte)7), dev.LastWrite);
        Assert.Equal(0x99, mem.Read8(0xA0000));
    }

    [Fact]
    public void UnmappedIoPort_ReadsFF()
    {
        Assert.Equal(0xFF, new IoBus().In8(0x3DA));
    }

    sealed class RecordingDevice : IMemoryDevice
    {
        public (uint, byte) LastWrite;
        public byte Read(uint address) => 0x99;
        public void Write(uint address, byte value) => LastWrite = (address, value);
    }
}
