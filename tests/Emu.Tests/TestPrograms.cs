using Emu.Core.X86;
using Emu.Machine;
using Emu.Machine.Video;

namespace Emu.Tests;

/// <summary>Máquinas sin discos que ejecutan pequeños programas en código máquina cargados en 1000:0000.</summary>
static class TestPrograms
{
    public const uint CodeBase = 0x10000;

    public static PcMachine NewMachine(FontSet? fonts = null)
    {
        var m = new PcMachine(new MachineOptions { Cpu = CpuModel.I80386, CyclesPerMs = 5_000, Fonts = fonts ?? FontSet.Blank() });
        m.Run(m.Scheduler.MsToTicks(300)); // POST
        return m;
    }

    /// <summary>Carga el programa (seguido de CLI/HLT) y deja la CPU lista para ejecutarlo con interrupciones activas.</summary>
    public static void Load(PcMachine m, params byte[] code)
    {
        for (int i = 0; i < code.Length; i++) m.Memory.Write8(CodeBase + (uint)i, code[i]);
        m.Memory.Write8(CodeBase + (uint)code.Length, 0xFA);     // CLI
        m.Memory.Write8(CodeBase + (uint)code.Length + 1, 0xF4); // HLT
        var cpu = m.Cpu;
        cpu.LoadSegment(SegmentRegister.CS, 0x1000);
        cpu.LoadSegment(SegmentRegister.DS, 0x0000);
        cpu.LoadSegment(SegmentRegister.ES, 0x0000);
        cpu.LoadSegment(SegmentRegister.SS, 0x0000);
        cpu.ESP = 0x7000;
        cpu.EIP = 0;
        cpu.Halted = false;
        cpu.SetFlag(Cpu.IF, true);
    }

    public static bool Finished(PcMachine m) => m.Cpu.Halted && !m.Cpu.InterruptsEnabled;

    /// <summary>Ejecuta hasta el CLI/HLT final o hasta <paramref name="maxMs"/> ms emulados.</summary>
    public static bool RunUntilFinished(PcMachine m, double maxMs = 1000)
    {
        for (double t = 0; t < maxMs && !Finished(m); t += 5) m.Run(m.Scheduler.MsToTicks(5));
        return Finished(m);
    }

    public static PcMachine Execute(params byte[] code)
    {
        var m = NewMachine();
        Load(m, code);
        Assert.True(RunUntilFinished(m), "El programa no terminó");
        return m;
    }

    /// <summary>Vacía el búfer de sonido de la máquina y devuelve las muestras.</summary>
    public static float[] DrainAudio(PcMachine m)
    {
        m.Mixer.Sync();
        return m.Mixer.Output.DrainMono();
    }
}
