using Emu.Core.Bus;
using Emu.Core.Timing;
using Emu.Hardware;

namespace Emu.Tests;

public class HardwareTests
{
    static DualPic InitializedPic()
    {
        var pic = new DualPic();
        pic.Out8(0x20, 0x11); pic.Out8(0x21, 0x08); pic.Out8(0x21, 0x04); pic.Out8(0x21, 0x01);
        pic.Out8(0xA0, 0x11); pic.Out8(0xA1, 0x70); pic.Out8(0xA1, 0x02); pic.Out8(0xA1, 0x01);
        pic.Out8(0x21, 0x00);
        pic.Out8(0xA1, 0x00);
        return pic;
    }

    [Fact]
    public void Pic_DeliversHighestPriorityFirst_AndBlocksUntilEoi()
    {
        var pic = InitializedPic();
        pic.RaiseIrq(1);
        pic.RaiseIrq(0);

        Assert.Equal(0x08, pic.AcknowledgeInterrupt()); // IRQ0 primero
        Assert.False(pic.HasPendingInterrupt);          // IRQ1 espera: IRQ0 en servicio
        pic.Out8(0x20, 0x20);                           // EOI
        Assert.True(pic.HasPendingInterrupt);
        Assert.Equal(0x09, pic.AcknowledgeInterrupt());
    }

    [Fact]
    public void Pic_SlaveInterruptsGoThroughCascade()
    {
        var pic = InitializedPic();
        pic.RaiseIrq(12);
        Assert.Equal(0x74, pic.AcknowledgeInterrupt());
        pic.Out8(0x20, 0x0B); // OCW3: leer ISR
        Assert.Equal(0x04, pic.In8(0x20)); // cascada en servicio en el maestro
    }

    [Fact]
    public void Pic_MaskedIrqIsNotDelivered()
    {
        var pic = InitializedPic();
        pic.Out8(0x21, 0x01);
        pic.RaiseIrq(0);
        Assert.False(pic.HasPendingInterrupt);
    }

    [Fact]
    public void Pit_Channel0_Fires18Point2TimesPerSecond()
    {
        var scheduler = new Scheduler(ticksPerMs: 1000);
        int irqs = 0;
        var pit = new Pit8254(scheduler, () => irqs++);
        pit.InitializeLikeBios();

        AdvanceMs(scheduler, 1000);
        Assert.InRange(irqs, 18, 19);
    }

    [Fact]
    public void Pit_LatchedCounterDecreases()
    {
        var scheduler = new Scheduler(ticksPerMs: 1000);
        var pit = new Pit8254(scheduler, () => { });
        pit.Out8(0x43, 0x34); // canal 0, modo 2
        pit.Out8(0x40, 0x00);
        pit.Out8(0x40, 0x10); // 4096

        AdvanceMs(scheduler, 1); // ~1193 pulsos
        pit.Out8(0x43, 0x00);    // latch
        int value = pit.In8(0x40) | pit.In8(0x40) << 8;
        Assert.InRange(value, 4096 - 1200, 4096 - 1180);
    }

    [Fact]
    public void Keyboard_DeliversScancodesOneAtATimeWithIrq1()
    {
        var scheduler = new Scheduler(ticksPerMs: 1000);
        int irqs = 0;
        var kbd = new Keyboard8042(scheduler, () => irqs++);
        kbd.Start();
        kbd.EnqueueFromHost(0x1E, 0x9E);

        AdvanceMs(scheduler, 2);
        Assert.Equal(1, irqs);
        Assert.Equal(0x01, kbd.In8(0x64) & 0x01);
        Assert.Equal(0x1E, kbd.In8(0x60));
        Assert.Equal(0x00, kbd.In8(0x64) & 0x01);

        AdvanceMs(scheduler, 2);
        Assert.Equal(2, irqs);
        Assert.Equal(0x9E, kbd.In8(0x60));
    }

    [Fact]
    public void Keyboard_SelfTestAndA20Commands()
    {
        var scheduler = new Scheduler(ticksPerMs: 1000);
        bool? a20 = null;
        var kbd = new Keyboard8042(scheduler, () => { }) { A20Changed = on => a20 = on };
        kbd.Out8(0x64, 0xAA);
        Assert.Equal(0x55, kbd.In8(0x60));
        kbd.Out8(0x64, 0xDD);
        Assert.False(a20);
        kbd.Out8(0x64, 0xD1);
        kbd.Out8(0x60, 0xDF);
        Assert.True(a20);
    }

    [Fact]
    public void Cmos_ReportsHostTimeInBcd_AndAcceptsChanges()
    {
        var cmos = new CmosRtc(640, 0, 0x40, 0);
        cmos.Out8(0x70, 0x04);
        int hour = CmosRtc.FromBcd(cmos.In8(0x71));
        Assert.InRange(Math.Abs(hour - DateTime.Now.Hour), 0, 1);

        cmos.Out8(0x70, 0x09);
        cmos.Out8(0x71, 0x95); // año 95
        Assert.Equal(95, cmos.Now.Year % 100);
        Assert.Equal(0x40, cmos.Read(0x10)); // A: 1,44 MB
    }

    [Fact]
    public void Vga_DacWritesAndReadsBack()
    {
        var vga = new VgaDevice(() => 0);
        vga.Out8(0x3C8, 5);
        vga.Out8(0x3C9, 10); vga.Out8(0x3C9, 20); vga.Out8(0x3C9, 30);
        vga.Out8(0x3C7, 5);
        Assert.Equal([10, 20, 30], new[] { vga.In8(0x3C9), vga.In8(0x3C9), vga.In8(0x3C9) });
    }

    [Fact]
    public void Vga_RetraceBitToggles()
    {
        double now = 0;
        var vga = new VgaDevice(() => now);
        var seen = new HashSet<int>();
        for (now = 0; now < 20; now += 0.01) seen.Add(vga.In8(0x3DA) & 0x08);
        Assert.Equal(2, seen.Count);
    }

    static void AdvanceMs(Scheduler scheduler, double ms)
    {
        long end = scheduler.Now + scheduler.MsToTicks(ms);
        while (scheduler.Now < end)
        {
            scheduler.Now = Math.Min(end, scheduler.NextEventTime);
            scheduler.RunDue();
        }
    }
}
