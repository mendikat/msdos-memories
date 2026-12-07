using Emu.Core.Bus;
using Emu.Core.X86;

namespace Emu.Tests;

/// <summary>
/// Modo protegido y paginación del 386 con programas escritos a mano (la suite SingleStepTests
/// del 386 solo cubre el modo real).
/// </summary>
public class ProtectedModeTests
{
    const uint CodeBase = 0x1000, GdtBase = 0x1100, GdtrAddr = 0x1200;

    sealed class Program
    {
        readonly List<byte> _bytes = [];
        public uint Here => CodeBase + (uint)_bytes.Count;
        public Program Emit(params byte[] b) { _bytes.AddRange(b); return this; }
        public Program Imm32(uint v) => Emit((byte)v, (byte)(v >> 8), (byte)(v >> 16), (byte)(v >> 24));
        public byte[] Bytes => [.. _bytes];
        public void Patch32(int index, uint v)
        {
            _bytes[index] = (byte)v; _bytes[index + 1] = (byte)(v >> 8);
            _bytes[index + 2] = (byte)(v >> 16); _bytes[index + 3] = (byte)(v >> 24);
        }
        public int Count => _bytes.Count;
    }

    static (Cpu cpu, MemoryBus mem) Machine(Program program)
    {
        var mem = new MemoryBus(4 * 1024 * 1024, addressBits: 32);
        // GDT: nulo, código 32 bits plano (08h), datos 32 bits planos (10h)
        mem.Load(GdtBase, [
            0, 0, 0, 0, 0, 0, 0, 0,
            0xFF, 0xFF, 0x00, 0x00, 0x00, 0x9A, 0xCF, 0x00,
            0xFF, 0xFF, 0x00, 0x00, 0x00, 0x92, 0xCF, 0x00,
        ]);
        mem.Load(GdtrAddr, [0x17, 0x00, (byte)(GdtBase & 0xFF), (byte)(GdtBase >> 8), 0x00, 0x00]);
        mem.Load(CodeBase, program.Bytes);
        var cpu = new Cpu(CpuModel.I80386, mem, new IoBus()) { CS = 0, IP = (ushort)CodeBase, SS = 0, SP = 0x0F00 };
        return (cpu, mem);
    }

    /// <summary>Entra en modo protegido y salta a código de 32 bits en el selector 08h.</summary>
    static Program EnterProtectedMode()
    {
        var p = new Program()
            .Emit(0xFA)                                                   // cli
            .Emit(0x0F, 0x01, 0x16, (byte)(GdtrAddr & 0xFF), (byte)(GdtrAddr >> 8)) // lgdt [GdtrAddr]
            .Emit(0x0F, 0x20, 0xC0)                                       // mov eax, cr0
            .Emit(0x0C, 0x01)                                             // or al, 1
            .Emit(0x0F, 0x22, 0xC0)                                       // mov cr0, eax
            .Emit(0x66, 0xEA);                                            // jmp dword 08h:pm32
        int patch = p.Count;
        p.Imm32(0).Emit(0x08, 0x00);
        p.Patch32(patch, p.Here);
        return p
            .Emit(0x66, 0xB8, 0x10, 0x00)                                 // mov ax, 10h
            .Emit(0x8E, 0xD8)                                             // mov ds, ax
            .Emit(0x8E, 0xC0)                                             // mov es, ax
            .Emit(0x8E, 0xD0)                                             // mov ss, ax
            .Emit(0xBC).Imm32(0x9000);                                    // mov esp, 9000h
    }

    static void RunUntilHalt(Cpu cpu)
    {
        for (int i = 0; i < 10_000 && !cpu.Halted; i++) cpu.Step();
        Assert.True(cpu.Halted, "No llegó al HLT");
        Assert.False(cpu.ShutdownPending, "Triple fallo");
    }

    [Fact]
    public void EntersProtectedMode_AndUses32BitFlatSegments()
    {
        var p = EnterProtectedMode()
            .Emit(0xC7, 0x05).Imm32(0x200000).Imm32(0x12345678)          // mov dword [200000h], 12345678h
            .Emit(0xA1).Imm32(0x200000)                                    // mov eax, [200000h]
            .Emit(0x50)                                                    // push eax (pila de 32 bits)
            .Emit(0xF4);                                                   // hlt
        var (cpu, mem) = Machine(p);
        RunUntilHalt(cpu);

        Assert.True(cpu.ProtectedMode);
        Assert.Equal(0x12345678u, cpu.EAX);
        Assert.Equal(0x12345678u, mem.Read32(0x200000));
        Assert.Equal(0x8FFCu, cpu.ESP);
        Assert.Equal(0x12345678u, mem.Read32(0x8FFC));
        var cs = cpu.GetSegment(SegmentRegister.CS);
        Assert.True(cs.Big);
        Assert.Equal(0xFFFFFFFFu, cs.Limit);
    }

    /// <summary>
    /// Como DOS/4GW Professional (GTA): el fallo de página va por una puerta de tarea a una tarea aparte, que recibe el
    /// código de error en su pila, asigna la página y vuelve con IRET (NT); la instrucción que falló se reintenta.
    /// </summary>
    [Fact]
    public void PageFault_ThroughTaskGate_RunsHandlerTask_AndIretReturnsToRetryTheInstruction()
    {
        const uint TssA = 0x3000, TssB = 0x3100, Idt = 0x4000, IdtrAddr = 0x1210;
        var p = EnterProtectedMode()
            .Emit(0x66, 0xB8, 0x18, 0x00)                                  // mov ax, 18h
            .Emit(0x0F, 0x00, 0xD8)                                        // ltr ax
            .Emit(0x0F, 0x01, 0x1D).Imm32(IdtrAddr)                        // lidt [IdtrAddr]
            .Emit(0xB8).Imm32(0x10000)                                     // mov eax, 10000h
            .Emit(0x0F, 0x22, 0xD8)                                        // mov cr3, eax
            .Emit(0x0F, 0x20, 0xC0)                                        // mov eax, cr0
            .Emit(0x0D).Imm32(0x80000000)                                  // or eax, 80000000h
            .Emit(0x0F, 0x22, 0xC0)                                        // mov cr0, eax
            .Emit(0xC7, 0x05).Imm32(0x400000).Imm32(0xCAFEBABE)           // mov dword [400000h], CAFEBABEh → #PF
            .Emit(0xF4);                                                   // hlt
        Assert.True(p.Count < 0x100); // el código no debe pisar la GDT

        // Manejador (tarea B) en 6000h
        const uint handler = 0x6000;
        byte[] handlerCode =
        [
            0x58,                                                          // pop eax (código de error)
            0xA3, 0x00, 0x50, 0x00, 0x00,                                  // mov [5000h], eax
            0x0F, 0x20, 0xD0,                                              // mov eax, cr2
            0xA3, 0x04, 0x50, 0x00, 0x00,                                  // mov [5004h], eax
            0xC7, 0x05, 0x00, 0x20, 0x01, 0x00, 0x03, 0x00, 0x20, 0x00,    // mov dword [12000h], 200003h (asigna la página)
            0x0F, 0x20, 0xD8, 0x0F, 0x22, 0xD8,                            // mov eax, cr3 / mov cr3, eax (vacía la TLB)
            0xCF,                                                          // iret → vuelve a la tarea A
            0xEB, 0xDF,                                                    // jmp handler (el siguiente fallo entra aquí)
        ];

        var (cpu, mem) = Machine(p);
        mem.Load(handler, handlerCode);
        // GDT: + TSS A (18h) y TSS B (20h), de 32 bits y libres
        mem.Load(GdtBase + 0x18, [0x67, 0x00, 0x00, 0x30, 0x00, 0x89, 0x00, 0x00, 0x67, 0x00, 0x00, 0x31, 0x00, 0x89, 0x00, 0x00]);
        mem.Load(GdtrAddr, [0x27, 0x00, (byte)(GdtBase & 0xFF), (byte)(GdtBase >> 8), 0x00, 0x00]);
        // IDT: vector 0Eh = puerta de tarea a la TSS B
        mem.Load(Idt + 0x0E * 8, [0x00, 0x00, 0x20, 0x00, 0x00, 0x85, 0x00, 0x00]);
        mem.Load(IdtrAddr, [0x77, 0x00, (byte)(Idt & 0xFF), (byte)(Idt >> 8), 0x00, 0x00]);
        // TSS A: el CR3 no se guarda al salir de una tarea (es un campo fijo), así que lo pone el sistema
        mem.Write32(TssA + 0x1C, 0x10000);
        // TSS B: la tarea del manejador, con su pila en 7000h
        mem.Write32(TssB + 0x1C, 0x10000);   // CR3
        mem.Write32(TssB + 0x20, handler);   // EIP
        mem.Write32(TssB + 0x24, 0x2);       // EFLAGS
        mem.Write32(TssB + 0x38, 0x7000);    // ESP
        mem.Write32(TssB + 0x48, 0x10);      // ES
        mem.Write32(TssB + 0x4C, 0x08);      // CS
        mem.Write32(TssB + 0x50, 0x10);      // SS
        mem.Write32(TssB + 0x54, 0x10);      // DS
        // Paginación: 0-4 MB identidad; la tabla de 4-8 MB empieza vacía (400000h no presente)
        mem.Write32(0x10000, 0x11000 | 3);
        mem.Write32(0x10004, 0x12000 | 3);
        for (uint i = 0; i < 1024; i++) mem.Write32(0x11000 + i * 4, (i << 12) | 3);

        RunUntilHalt(cpu);

        Assert.Equal(0xCAFEBABEu, mem.Read32(0x200000)); // la instrucción se reintentó tras asignar la página
        Assert.Equal(2u, mem.Read32(0x5000));            // código de error: escritura, página no presente
        Assert.Equal(0x400000u, mem.Read32(0x5004));     // CR2
        Assert.Equal(0x18u, mem.Read32(TssB) & 0xFFFF);   // enlace a la tarea anterior
        Assert.Equal(0x89, mem.Read8(GdtBase + 0x20 + 5)); // B queda libre tras el IRET
        Assert.Equal(0x8B, mem.Read8(GdtBase + 0x18 + 5)); // A sigue ocupada (es la actual)

        Assert.Equal(1L, cpu.FaultCounts[14]);
    }

    [Fact]
    public void Paging_MapsLinearToPhysical_AndSetsAccessedDirty()
    {
        var p = EnterProtectedMode()
            .Emit(0xB8).Imm32(0x10000)                                     // mov eax, 10000h (directorio)
            .Emit(0x0F, 0x22, 0xD8)                                        // mov cr3, eax
            .Emit(0x0F, 0x20, 0xC0)                                        // mov eax, cr0
            .Emit(0x0D).Imm32(0x80000000)                                  // or eax, 80000000h
            .Emit(0x0F, 0x22, 0xC0)                                        // mov cr0, eax
            .Emit(0xC7, 0x05).Imm32(0x400000).Imm32(0xCAFEBABE)           // mov dword [400000h], CAFEBABEh
            .Emit(0xF4);
        var (cpu, mem) = Machine(p);

        // Directorio en 10000h: tabla 0 (identidad 0-4 MB) en 11000h, tabla 1 en 12000h
        mem.Write32(0x10000, 0x11000 | 3);
        mem.Write32(0x10004, 0x12000 | 3);
        for (uint i = 0; i < 1024; i++) mem.Write32(0x11000 + i * 4, (i << 12) | 3);
        mem.Write32(0x12000, 0x200000 | 3); // 400000h lineal → 200000h físico

        RunUntilHalt(cpu);

        Assert.True(cpu.PagingEnabled);
        Assert.Equal(0xCAFEBABEu, mem.Read32(0x200000));
        Assert.Equal(0u, mem.Read32(0x400000 & 0x3FFFFF)); // la página física 0 no se tocó
        Assert.Equal(0x60u, mem.Read32(0x12000) & 0x60);   // accedida + sucia
        Assert.Equal(0x20u, mem.Read32(0x10004) & 0x20);   // directorio accedido
    }

    [Fact]
    public void LoadingNullSelectorIntoSs_RaisesGeneralProtection()
    {
        // IDT con un manejador de #GP (vector 13) que hace HLT
        var p = EnterProtectedMode();
        uint handlerAt = 0x3000;
        p.Emit(0x0F, 0x01, 0x1D).Imm32(0x1300)                            // lidt [1300h]
         .Emit(0x31, 0xC0)                                                 // xor eax, eax
         .Emit(0x8E, 0xD0)                                                 // mov ss, ax → #GP(0)
         .Emit(0xF4);
        var (cpu, mem) = Machine(p);
        mem.Load(0x1300, [0xFF, 0x00, 0x00, 0x14, 0x00, 0x00]);           // IDTR: límite FFh, base 1400h
        uint gate = 0x1400 + 13 * 8;
        mem.Load(gate, [(byte)handlerAt, (byte)(handlerAt >> 8), 0x08, 0x00, 0x00, 0x8E, 0x00, 0x00]); // puerta de interrupción de 32 bits
        mem.Write8(handlerAt, 0xF4);

        RunUntilHalt(cpu);

        Assert.Equal(handlerAt + 1, cpu.EIP);
        Assert.Equal(0u, mem.Read32(cpu.ESP));           // código de error 0
        Assert.Equal(0x08u, mem.Read32(cpu.ESP + 8));    // CS apilado
    }

    /// <summary>
    /// INT n en V86 con IOPL 3 hacia una puerta que el programa no puede usar (vacía, como las deja EMM386, o con
    /// DPL 0) provoca #GP con código de error vector·8+2 y EIP apuntando al INT, que es como EMM386 las refleja.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SoftwareInterruptInV86_ToUnusableGate_RaisesGpWithIdtErrorCode(bool dpl0Gate)
    {
        uint gpHandler = 0x3000, v86Code = 0x2000;
        var p = EnterProtectedMode()
            .Emit(0x0F, 0x01, 0x1D).Imm32(0x1300)                          // lidt [1300h]
            .Emit(0x66, 0xB8, 0x18, 0x00)                                  // mov ax, 18h
            .Emit(0x0F, 0x00, 0xD8)                                        // ltr ax
            .Emit(0x6A, 0x00, 0x6A, 0x00, 0x6A, 0x00, 0x6A, 0x00)          // push gs, fs, ds, es = 0
            .Emit(0x6A, 0x00)                                              // push ss = 0
            .Emit(0x68).Imm32(0x0F00)                                      // push esp
            .Emit(0x68).Imm32(0x00023002)                                  // push eflags: VM, IOPL 3
            .Emit(0x6A, 0x00)                                              // push cs = 0
            .Emit(0x68).Imm32(v86Code)                                     // push eip
            .Emit(0xCF);                                                   // iretd → V86
        var (cpu, mem) = Machine(p);
        // GDT ampliada con una TSS de 32 bits (selector 18h) en 5000h: ESP0 = 8000h, SS0 = 10h
        mem.Load(GdtBase + 0x18, [0x67, 0x00, 0x00, 0x50, 0x00, 0x89, 0x00, 0x00]);
        mem.Load(GdtrAddr, [0x1F, 0x00, (byte)(GdtBase & 0xFF), (byte)(GdtBase >> 8), 0x00, 0x00]);
        mem.Write32(0x5004, 0x8000);
        mem.Write32(0x5008, 0x10);
        mem.Load(0x1300, [0xFF, 0x00, 0x00, 0x14, 0x00, 0x00]);            // IDTR: límite FFh, base 1400h
        mem.Load(0x1400 + 13 * 8, [(byte)gpHandler, (byte)(gpHandler >> 8), 0x08, 0x00, 0x00, 0x8E, 0x00, 0x00]);
        if (dpl0Gate) mem.Load(0x1400 + 0x16 * 8, [0x00, 0x40, 0x08, 0x00, 0x00, 0x8E, 0x00, 0x00]);
        mem.Load(v86Code, [0xCD, 0x16, 0xF4]);                            // int 16h; hlt
        mem.Write8(gpHandler, 0xF4);

        RunUntilHalt(cpu);

        Assert.False(cpu.Virtual8086);
        Assert.Equal(gpHandler + 1, cpu.EIP);
        Assert.Equal(0x16u * 8 + 2, mem.Read32(cpu.ESP));                  // código de error: vector 16h de la IDT
        Assert.Equal(v86Code, mem.Read32(cpu.ESP + 4));                     // EIP del INT, para reflejarlo
        Assert.Equal(0x20000u, mem.Read32(cpu.ESP + 12) & 0x20000);         // EFLAGS apilado con VM
        Assert.Equal(1, cpu.FaultCounts[13]);
    }
}
