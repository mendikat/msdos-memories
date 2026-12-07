using Emu.Core.Timing;
using Emu.Hardware;

namespace Emu.Tests;

/// <summary>Ratón PS/2: canal auxiliar del 8042 e interfaz INT 15h C2h del BIOS (la que usa Windows 3.x).</summary>
public class Ps2MouseTests
{
    [Fact]
    public void Keyboard8042_AuxChannel_DeliversMouseBytesWithIrq12()
    {
        var scheduler = new Scheduler(ticksPerMs: 1000);
        int irq1 = 0, irq12 = 0;
        var kbd = new Keyboard8042(scheduler, () => irq1++) { AuxIrq = () => irq12++ };
        kbd.Start();
        kbd.Out8(0x64, 0x60); // byte de comando: IRQ1 e IRQ12, puerto auxiliar activo
        kbd.Out8(0x60, 0x47);

        // Comando F4h al ratón (por D4h): responde FAh por el canal auxiliar
        kbd.Out8(0x64, 0xD4);
        kbd.Out8(0x60, 0xF4);
        Assert.Equal(0x21, kbd.In8(0x64) & 0x21);
        Assert.Equal(0xFA, kbd.In8(0x60));
        Assert.True(kbd.AuxReporting);

        kbd.EnqueueAuxPacket(0x08, 5, 0xFE);
        var bytes = new List<byte>();
        for (int i = 0; i < 10 && bytes.Count < 3; i++)
        {
            Advance(scheduler, 1);
            if ((kbd.In8(0x64) & 0x21) == 0x21) bytes.Add(kbd.In8(0x60));
        }
        Assert.Equal([0x08, 5, 0xFE], bytes);
        Assert.Equal(4, irq12);
        Assert.Equal(0, irq1);

        // Con el puerto auxiliar deshabilitado (A7h) los bytes esperan
        kbd.Out8(0x64, 0xA7);
        kbd.EnqueueAuxPacket(0x08, 1, 0);
        Advance(scheduler, 2);
        Assert.Equal(0, kbd.In8(0x64) & 0x01);
        kbd.Out8(0x64, 0xA8);
        Advance(scheduler, 1);
        Assert.Equal(0x21, kbd.In8(0x64) & 0x21);
    }

    [Fact]
    public void Int15C2_CallsTheHandlerWithEachPacket()
    {
        var m = TestPrograms.NewMachine();
        byte[] code = new byte[0x60];
        byte[] main =
        [
            0xCD, 0x11,                   // int 11h
            0xA3, 0x20, 0x05,             // mov [0520h],ax
            0x8C, 0xC8,                   // mov ax,cs
            0x8E, 0xC0,                   // mov es,ax
            0xBB, 0x40, 0x00,             // mov bx,0040h
            0xB8, 0x07, 0xC2,             // mov ax,C207h
            0xCD, 0x15,                   // int 15h
            0xB8, 0x00, 0xC2,             // mov ax,C200h
            0xB7, 0x01,                   // mov bh,1
            0xCD, 0x15,                   // int 15h
            0x88, 0x26, 0x22, 0x05,       // mov [0522h],ah
            0xFB,                         // sti
            0x80, 0x3E, 0x10, 0x05, 0x00, // cmp byte [0510h],0
            0x74, 0xF9,                   // je (cmp)
            0xFA, 0xF4,                   // cli; hlt
        ];
        byte[] handler =
        [
            0x55,                         // push bp
            0x89, 0xE5,                   // mov bp,sp
            0x8B, 0x46, 0x0C,             // mov ax,[bp+12]  estado
            0xA3, 0x00, 0x05,
            0x8B, 0x46, 0x0A,             // mov ax,[bp+10]  X
            0xA3, 0x02, 0x05,
            0x8B, 0x46, 0x08,             // mov ax,[bp+8]   Y
            0xA3, 0x04, 0x05,
            0xC6, 0x06, 0x10, 0x05, 0x01, // mov byte [0510h],1
            0x5D,                         // pop bp
            0xCB,                         // retf
        ];
        main.CopyTo(code, 0);
        handler.CopyTo(code, 0x40);
        TestPrograms.Load(m, code);
        m.Run(m.Scheduler.MsToTicks(10));

        m.HostMouse.MoveTo(0.6, 0.4); // a la derecha y hacia arriba
        m.HostMouse.SetButton(Emu.Machine.Input.HostMouse.Left, true);
        Assert.True(TestPrograms.RunUntilFinished(m, 500), "La rutina PS/2 no se llamó");

        Assert.Equal(0x0004, m.Memory.Read16(0x520) & 0x0004); // hay dispositivo apuntador
        Assert.Equal(0, m.Memory.Read8(0x522));                // C200h sin error
        ushort status = m.Memory.Read16(0x500);
        Assert.Equal(0x09, status & 0x0F);                     // bit 3 siempre y botón izquierdo
        Assert.Equal(0, status & 0x30);                        // X e Y positivas (Y hacia arriba)
        Assert.Equal(2, m.Memory.Read16(0x502));               // paquetes de 2 cuentas como mucho
        Assert.Equal(2, m.Memory.Read16(0x504));
    }

    static void Advance(Scheduler scheduler, double ms)
    {
        long end = scheduler.Now + scheduler.MsToTicks(ms);
        while (scheduler.Now < end)
        {
            scheduler.Now = Math.Min(end, scheduler.NextEventTime);
            scheduler.RunDue();
        }
    }
}
