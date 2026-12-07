namespace Emu.Tests;

/// <summary>INT 15h AH=86h: espera de CX:DX microsegundos.</summary>
public class BiosWaitTests
{
    [Fact]
    public void Int15_86h_WaitsTheRequestedTime_WithTheTimerRunning()
    {
        var m = TestPrograms.NewMachine();
        TestPrograms.Load(m,
            0xB9, 0x03, 0x00,       // mov cx,0003h
            0xBA, 0x40, 0x0D,       // mov dx,0D40h   → 30D40h = 200.000 µs
            0xB4, 0x86,             // mov ah,86h
            0xF9,                   // stc
            0xCD, 0x15,             // int 15h
            0x9C,                   // pushf
            0x58,                   // pop ax         (flags del retorno, para comprobar CF)
            0xA3, 0x00, 0x05);      // mov [0500h],ax
        double start = m.Scheduler.NowMs;
        uint ticks0 = m.Memory.Read16(0x46C);
        Assert.True(TestPrograms.RunUntilFinished(m, 2000));
        double elapsed = m.Scheduler.NowMs - start;

        Assert.InRange(elapsed, 200, 215);
        Assert.Equal(0, m.Memory.Read16(0x500) & 1);               // CF=0
        Assert.InRange((int)(m.Memory.Read16(0x46C) - ticks0), 3, 4);      // ~3,6 tics de 55 ms durante la espera
    }

    [Fact]
    public void Int15_86h_ZeroMicroseconds_ReturnsAtOnce()
    {
        var m = TestPrograms.Execute(
            0x31, 0xC9,             // xor cx,cx
            0x31, 0xD2,             // xor dx,dx
            0xB4, 0x86,             // mov ah,86h
            0xCD, 0x15,             // int 15h
            0x88, 0x26, 0x00, 0x05);// mov [0500h],ah
        Assert.Equal(0, m.Memory.Read8(0x500));
    }
}
