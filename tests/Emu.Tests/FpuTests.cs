using Emu.Core.Bus;
using Emu.Core.X86;

namespace Emu.Tests;

/// <summary>Coprocesador x87 del 486DX (y su ausencia en el 386).</summary>
public class FpuTests
{
    const ushort Origin = 0x0100;

    static (Cpu cpu, MemoryBus mem) Run(CpuModel model, params byte[] code)
    {
        var mem = new MemoryBus(1024 * 1024, addressBits: 20);
        mem.Load(Origin, code);
        var cpu = new Cpu(model, mem, new IoBus())
        {
            CS = 0, IP = Origin, SS = 0, SP = 0xFFFE, DS = 0, ES = 0,
        };
        return (cpu, mem);
    }

    static void RunUntilHalt(Cpu cpu)
    {
        for (int i = 0; i < 1000 && !cpu.Halted; i++) cpu.Step();
        Assert.True(cpu.Halted, "El programa no llegó al HLT.");
    }

    [Fact]
    public void Detection_FnInitThenStatusAndControlWords()
    {
        // mov ax,1234h / fninit / fnstsw ax / fnstcw [200h] / hlt
        byte[] code = [0xB8, 0x34, 0x12, 0xDB, 0xE3, 0xDF, 0xE0, 0xD9, 0x3E, 0x00, 0x02, 0xF4];

        var (cpu, mem) = Run(CpuModel.I80486, code);
        mem.Write16(0x200, 0x5A5A);
        RunUntilHalt(cpu);
        Assert.Equal(0, cpu.AX);
        Assert.Equal(0x037F, mem.Read16(0x200));
        Assert.True(cpu.HasFpu);

        // Sin coprocesador las instrucciones ESC no hacen nada: así lo detectan los programas
        var (c386, m386) = Run(CpuModel.I80386, code);
        m386.Write16(0x200, 0x5A5A);
        RunUntilHalt(c386);
        Assert.Equal(0x1234, c386.AX);
        Assert.Equal(0x5A5A, m386.Read16(0x200));
    }

    [Fact]
    public void Fld1PlusPi_StoredAsRoundedInteger()
    {
        // fninit / fld1 / fldpi / faddp st(1),st / fistp word [200h] / hlt
        var (cpu, mem) = Run(CpuModel.I80486, 0xDB, 0xE3, 0xD9, 0xE8, 0xD9, 0xEB, 0xDE, 0xC1, 0xDF, 0x1E, 0x00, 0x02, 0xF4);
        RunUntilHalt(cpu);
        Assert.Equal(4, mem.Read16(0x200));
    }

    [Fact]
    public void IntegerCompare_SetsConditionCodesForSahf()
    {
        // fninit / fild word [200h] / ficomp word [202h] / fnstsw ax / sahf / hlt   (7 < 9)
        var (cpu, mem) = Run(CpuModel.I80486, 0xDB, 0xE3, 0xDF, 0x06, 0x00, 0x02, 0xDE, 0x1E, 0x02, 0x02, 0xDF, 0xE0, 0x9E, 0xF4);
        mem.Write16(0x200, 7);
        mem.Write16(0x202, 9);
        RunUntilHalt(cpu);
        Assert.True(cpu.GetFlag(Cpu.CF));   // C0
        Assert.False(cpu.GetFlag(Cpu.ZF));  // C3
    }

    [Fact]
    public void Extended80Bit_RoundTripsAndSqrt()
    {
        // fld qword [300h] / fstp tword [310h] / fld tword [310h] / fsqrt / fstp qword [320h] / hlt
        var (cpu, mem) = Run(CpuModel.I80486,
            0xDD, 0x06, 0x00, 0x03, 0xDB, 0x3E, 0x10, 0x03, 0xDB, 0x2E, 0x10, 0x03, 0xD9, 0xFA, 0xDD, 0x1E, 0x20, 0x03, 0xF4);
        mem.Load(0x300, BitConverter.GetBytes(3.5));
        RunUntilHalt(cpu);

        // 3,5 en 80 bits: mantisa E000000000000000h, signo y exponente 4000h
        Assert.Equal(0xE0000000u, mem.Read32(0x314));
        Assert.Equal(0u, mem.Read32(0x310));
        Assert.Equal(0x4000, mem.Read16(0x318));

        byte[] result = new byte[8];
        for (int i = 0; i < 8; i++) result[i] = mem.Read8((uint)(0x320 + i));
        Assert.Equal(Math.Sqrt(3.5), BitConverter.ToDouble(result));
    }

    [Fact]
    public void ReverseSubtractForms_FollowIntelEncoding()
    {
        // fninit / fild word [200h] (10) / fild word [202h] (3) → st0=3, st1=10
        // dc e9 = fsub st(1),st  → st1 = 10 - 3 = 7
        // de e1 = fsubrp st(1),st → st1 = st0 - st1 = 3 - 7 = -4, pop
        // fistp word [204h] / hlt
        var (cpu, mem) = Run(CpuModel.I80486,
            0xDB, 0xE3, 0xDF, 0x06, 0x00, 0x02, 0xDF, 0x06, 0x02, 0x02, 0xDC, 0xE9, 0xDE, 0xE1, 0xDF, 0x1E, 0x04, 0x02, 0xF4);
        mem.Write16(0x200, 10);
        mem.Write16(0x202, 3);
        RunUntilHalt(cpu);
        Assert.Equal(unchecked((ushort)-4), mem.Read16(0x204));
    }
}
