using Emu.Core.Bus;
using Emu.Core.X86;

namespace Emu.Tests;

/// <summary>Pruebas de comportamiento que distinguen modelos o que la suite del 8088 no cubre (interrupciones, REP, 186).</summary>
public class CpuTests
{
    const ushort Origin = 0x0100;

    static (Cpu cpu, MemoryBus mem) Machine(CpuModel model, params byte[] code)
    {
        var mem = new MemoryBus(1024 * 1024, addressBits: 20);
        mem.Load(Origin, code);
        var cpu = new Cpu(model, mem, new IoBus())
        {
            CS = 0, IP = Origin, SS = 0, SP = 0xFFFE, DS = 0, ES = 0,
        };
        return (cpu, mem);
    }

    static void RunUntilHalt(Cpu cpu, int maxSteps = 10_000)
    {
        for (int i = 0; i < maxSteps && !cpu.Halted; i++) cpu.Step();
        Assert.True(cpu.Halted, "El programa no llegó al HLT.");
    }

    [Fact]
    public void Reset_StartsAtFFFF0()
    {
        var (cpu, _) = Machine(CpuModel.I8086);
        cpu.Reset();
        Assert.Equal(0xFFFF, cpu.CS);
        Assert.Equal(0, cpu.IP);
        Assert.Equal(0xF002, cpu.Flags); // bits 12-15 siempre a 1 en el 8086
    }

    [Theory]
    [InlineData(CpuModel.I8086, 0xFFFC)] // apila SP ya decrementado
    [InlineData(CpuModel.I80186, 0xFFFC)]
    public void PushSp_PushesDecrementedValueOn8086And186(CpuModel model, int expected)
    {
        var (cpu, mem) = Machine(model, 0x54, 0xF4); // push sp / hlt
        RunUntilHalt(cpu);
        Assert.Equal(expected, mem.Read16(0xFFFC));
    }

    [Fact]
    public void ShiftCount_IsMaskedTo5BitsOn186ButNotOn8086()
    {
        // mov ax,1 / mov cl,33 / shl ax,cl / hlt
        byte[] code = [0xB8, 0x01, 0x00, 0xB1, 33, 0xD3, 0xE0, 0xF4];

        var (c86, _) = Machine(CpuModel.I8086, code);
        RunUntilHalt(c86);
        Assert.Equal(0, c86.AX); // 33 desplazamientos reales

        var (c186, _) = Machine(CpuModel.I80186, code);
        RunUntilHalt(c186);
        Assert.Equal(2, c186.AX); // 33 & 31 = 1
    }

    [Fact]
    public void Opcode60_IsJccAliasOn8086_AndPushaOn186()
    {
        // 60 02 = JO +2 en el 8086 (OF=0: no salta); PUSHA en el 186
        byte[] code = [0x60, 0xF4];
        var (c86, _) = Machine(CpuModel.I8086, 0x60, 0x00, 0xF4);
        RunUntilHalt(c86);
        Assert.Equal(0xFFFE, c86.SP);

        var (c186, _) = Machine(CpuModel.I80186, code);
        RunUntilHalt(c186);
        Assert.Equal(0xFFFE - 16, c186.SP);
    }

    [Fact]
    public void InvalidOpcode_RaisesInt6On186()
    {
        // IVT[6] → 0000:0200, donde hay un HLT
        var (cpu, mem) = Machine(CpuModel.I80186, 0x63, 0x90);
        mem.Write16(6 * 4, 0x0200);
        mem.Write16(6 * 4 + 2, 0x0000);
        mem.Write8(0x0200, 0xF4);
        RunUntilHalt(cpu);
        Assert.Equal(Origin, mem.Read16(cpu.SP)); // IP apilado = la instrucción que falló
    }

    [Fact]
    public void RepMovsb_RunsOneIterationPerStep()
    {
        // mov si,200h / mov di,300h / mov cx,4 / rep movsb / hlt
        var (cpu, mem) = Machine(CpuModel.I8086,
            0xBE, 0x00, 0x02, 0xBF, 0x00, 0x03, 0xB9, 0x04, 0x00, 0xF3, 0xA4, 0xF4);
        mem.Load(0x200, "ABCD"u8);

        for (int i = 0; i < 3; i++) cpu.Step();
        int iterations = 0;
        do { cpu.Step(); iterations++; } while (cpu.RepeatPending);

        Assert.Equal(4, iterations);
        Assert.Equal(0, cpu.CX);
        Assert.Equal("ABCD"u8.ToArray(), mem.Ram[0x300..0x304]);
    }

    [Fact]
    public void ExternalInterrupt_IsServicedWhenIfSet_AndDelayedAfterSti()
    {
        // sti / nop / hlt
        var (cpu, mem) = Machine(CpuModel.I8086, 0xFB, 0x90, 0xF4);
        mem.Write16(8 * 4, 0x0400); // IRQ0 → vector 8 → 0000:0400
        mem.Write8(0x0400, 0xF4);
        var pic = new FakePic(8);
        cpu.InterruptSource = pic;

        cpu.Step(); // STI
        cpu.Step(); // NOP: la sombra de STI impide atender la interrupción antes
        Assert.Equal(Origin + 2, cpu.IP);
        cpu.Step(); // ahora sí se atiende
        Assert.Equal(0x0400, cpu.IP);
        Assert.Equal(1, pic.Acknowledged);
    }

    [Fact]
    public void Hlt_IsWokenByInterrupt()
    {
        var (cpu, mem) = Machine(CpuModel.I8086, 0xF4);
        mem.Write16(9 * 4, 0x0400);
        mem.Write8(0x0400, 0xF4);
        cpu.Flags = (ushort)Cpu.IF;
        cpu.Step();
        Assert.True(cpu.Halted);

        cpu.InterruptSource = new FakePic(9);
        cpu.Step();
        Assert.False(cpu.Halted);
        Assert.Equal(0x0400, cpu.IP);
    }

    [Fact]
    public void Idiv_RejectsMinimumQuotientOn8086_AcceptsOn186()
    {
        // mov ax,-256 / mov bl,2 / idiv bl / hlt  → cociente -128
        byte[] code = [0xB8, 0x00, 0xFF, 0xB3, 0x02, 0xF6, 0xFB, 0xF4];

        var (c86, m86) = Machine(CpuModel.I8086, code);
        m86.Write16(0, 0x0400);
        m86.Write8(0x0400, 0xF4);
        RunUntilHalt(c86);
        Assert.Equal(0x0401, c86.IP); // saltó al manejador de INT 0

        var (c186, _) = Machine(CpuModel.I80186, code);
        RunUntilHalt(c186);
        Assert.Equal(0x80, c186.AL);
    }

    [Fact]
    public void Enter_And_Leave_BuildStackFrame()
    {
        // mov bp,1234h / enter 8,0 / leave / hlt
        var (cpu, _) = Machine(CpuModel.I80186, 0xBD, 0x34, 0x12, 0xC8, 0x08, 0x00, 0x00, 0xC9, 0xF4);
        cpu.Step(); cpu.Step();
        Assert.Equal(0xFFFC, cpu.BP);
        Assert.Equal(0xFFFC - 8, cpu.SP);
        RunUntilHalt(cpu);
        Assert.Equal(0x1234, cpu.BP);
        Assert.Equal(0xFFFE, cpu.SP);
    }

    sealed class FakePic(byte vector) : IInterruptSource
    {
        public int Acknowledged;
        public bool HasPendingInterrupt => Acknowledged == 0;

        public byte AcknowledgeInterrupt()
        {
            Acknowledged++;
            return vector;
        }
    }
}
