using Emu.Core.X86;
using Emu.Storage;

namespace Emu.Machine.Bios;

/// <summary>INT 13h: disquete (unidad 00h) y disco duro (80h) mediante CHS.</summary>
public sealed partial class PcBios
{
    const byte StatusOk = 0x00, StatusBadCommand = 0x01, StatusSectorNotFound = 0x04,
               StatusWriteProtected = 0x03, StatusMediaChanged = 0x06, StatusTimeout = 0x80;

    DiskDrive? DriveFor(byte dl) => dl switch
    {
        0x00 => _m.FloppyA,
        0x80 when _m.HardDisk.Media != null => _m.HardDisk,
        _ => null,
    };

    void Int13()
    {
        byte function = Cpu.AH;
        byte dl = Cpu.DL;
        var drive = DriveFor(dl);

        if (drive is null)
        {
            if (function == 0x15) { Cpu.AH = 0; SetCallerFlag(Cpu.CF, false); return; } // no hay unidad
            if (function == 0x08 && dl >= 0x80) { Cpu.DL = 0; } // ningún disco duro más
            Finish(dl, dl < 0x80 ? StatusTimeout : StatusBadCommand);
            return;
        }

        switch (function)
        {
            case 0x00: Finish(dl, StatusOk); break;
            case 0x01:
            {
                byte last = dl < 0x80 ? Bda8(0x41) : Bda8(0x74);
                Cpu.AH = last;
                SetCallerFlag(Cpu.CF, last != 0);
                break;
            }
            case 0x02: Transfer(drive, write: false); break;
            case 0x03: Transfer(drive, write: true); break;
            case 0x04: Verify(drive); break;
            case 0x05: Finish(dl, drive.Media is null ? StatusTimeout : drive.Media.IsReadOnly ? StatusWriteProtected : StatusOk); break;
            case 0x08: GetParameters(drive); break;
            case 0x09: case 0x0C: case 0x0D: case 0x10: case 0x11: case 0x14:
                Finish(dl, drive.Media is null ? StatusTimeout : StatusOk);
                break;
            case 0x15:
                if (drive.IsFloppy) Cpu.AH = 0x02; // disquetera con línea de cambio
                else
                {
                    Cpu.AH = 0x03;
                    long sectors = drive.Geometry.TotalSectors;
                    Cpu.CX = (ushort)(sectors >> 16);
                    Cpu.DX = (ushort)sectors;
                }
                SetCallerFlag(Cpu.CF, false);
                break;
            case 0x16:
                if (drive.Media is null || drive.Changed)
                {
                    if (drive.Media != null) drive.Changed = false;
                    Finish(dl, StatusMediaChanged);
                }
                else Finish(dl, StatusOk);
                break;
            case 0x17: Finish(dl, StatusOk); break;
            case 0x18:
                Cpu.ES = RomSeg;
                Cpu.DI = DisketteTable;
                Finish(dl, StatusOk);
                break;
            // Extensiones de disco (EDD 1.1): direccionamiento LBA para discos de cualquier tamaño
            case 0x41 when !drive.IsFloppy && Cpu.BX == 0x55AA:
                Cpu.BX = 0xAA55;
                Cpu.AH = 0x21; // EDD 1.1
                Cpu.CX = 0x0001; // AH=42h-44h, 47h y 48h
                SetCallerFlag(Cpu.CF, false);
                break;
            case 0x42 when !drive.IsFloppy: ExtendedTransfer(drive, write: false); break;
            case 0x43 when !drive.IsFloppy: ExtendedTransfer(drive, write: true); break;
            case 0x44 when !drive.IsFloppy: ExtendedTransfer(drive, write: false, verifyOnly: true); break;
            case 0x47 when !drive.IsFloppy: // búsqueda: basta con que el LBA exista
            {
                var (lba, _, _) = ReadAddressPacket();
                Finish(dl, lba < drive.Media!.SectorCount ? StatusOk : StatusSectorNotFound);
                break;
            }
            case 0x48 when !drive.IsFloppy: ExtendedParameters(drive); break;
            default:
                Finish(dl, StatusBadCommand);
                break;
        }
    }

    /// <summary>Paquete de dirección de disco en DS:SI: LBA, número de sectores y dirección del búfer.</summary>
    (long Lba, int Count, uint Buffer) ReadAddressPacket()
    {
        uint p = Linear(Cpu.DS, Cpu.SI);
        int count = Mem.Read16(p + 2);
        uint buffer = Linear(Mem.Read16(p + 6), Mem.Read16(p + 4));
        long lba = (long)Mem.Read32(p + 8) | (long)Mem.Read32(p + 12) << 32;
        return (lba, count, buffer);
    }

    void ExtendedTransfer(DiskDrive drive, bool write, bool verifyOnly = false)
    {
        var media = drive.Media!;
        uint packet = Linear(Cpu.DS, Cpu.SI);
        var (lba, count, buffer) = ReadAddressPacket();
        if (write && media.IsReadOnly)
        {
            Mem.Write16(packet + 2, 0);
            Finish(drive.Number, StatusWriteProtected);
            return;
        }
        int done = verifyOnly
            ? (int)Math.Clamp(media.SectorCount - lba, 0, count)
            : TransferLba(media, lba, count, buffer, write);
        Mem.Write16(packet + 2, (ushort)done); // sectores realmente transferidos
        Finish(drive.Number, done == count ? StatusOk : StatusSectorNotFound);
    }

    void ExtendedParameters(DiskDrive drive)
    {
        uint p = Linear(Cpu.DS, Cpu.SI);
        int size = Mem.Read16(p);
        if (size < 0x1A) { Finish(drive.Number, StatusBadCommand); return; }
        var g = drive.Geometry;
        Mem.Write16(p, 0x1A);
        Mem.Write16(p + 2, 0x0002); // la geometría CHS es válida
        Mem.Write32(p + 4, (uint)g.Cylinders);
        Mem.Write32(p + 8, (uint)g.Heads);
        Mem.Write32(p + 12, (uint)g.SectorsPerTrack);
        long total = drive.Media!.SectorCount;
        Mem.Write32(p + 16, (uint)total);
        Mem.Write32(p + 20, (uint)(total >> 32));
        Mem.Write16(p + 24, (ushort)IBlockDevice.SectorSize);
        Finish(drive.Number, StatusOk);
    }

    /// <summary>Lee o escribe sectores entre la imagen y la memoria. Devuelve cuántos se han transferido.</summary>
    int TransferLba(IBlockDevice media, long lba, int count, uint address, bool write)
    {
        int available = (int)Math.Clamp(media.SectorCount - lba, 0, count);
        if (available == 0) return 0;
        var buffer = new byte[available * IBlockDevice.SectorSize];
        try
        {
            if (write)
            {
                for (int i = 0; i < buffer.Length; i++) buffer[i] = Mem.Read8(address + (uint)i);
                media.Write(lba, buffer);
            }
            else
            {
                media.Read(lba, buffer);
                for (int i = 0; i < buffer.Length; i++) Mem.Write8(address + (uint)i, buffer[i]);
            }
        }
        catch (IOException)
        {
            return 0;
        }
        return available;
    }

    void Finish(byte dl, byte status)
    {
        Cpu.AH = status;
        SetCallerFlag(Cpu.CF, status != 0);
        if (dl < 0x80) SetBda8(0x41, status);
        else SetBda8(0x74, status);
    }

    /// <summary>Decodifica CX/DH al estilo INT 13h y devuelve el LBA, o null si está fuera de la geometría.</summary>
    long? ChsToLba(DiskDrive drive)
    {
        int cylinder = Cpu.CH | ((Cpu.CL & 0xC0) << 2);
        int sector = Cpu.CL & 0x3F;
        return drive.Geometry.ToLba(cylinder, Cpu.DH, sector);
    }

    void Transfer(DiskDrive drive, bool write)
    {
        int count = Cpu.AL;
        var media = drive.Media;
        if (media is null) { Cpu.AL = 0; Finish(drive.Number, StatusTimeout); return; }
        if (count == 0) { Finish(drive.Number, StatusBadCommand); return; }
        if (write && media.IsReadOnly) { Cpu.AL = 0; Finish(drive.Number, StatusWriteProtected); return; }

        long? lba = ChsToLba(drive);
        if (lba is null) { Cpu.AL = 0; Finish(drive.Number, StatusSectorNotFound); return; }

        int available = TransferLba(media, lba.Value, count, Linear(Cpu.ES, Cpu.BX), write);
        Cpu.AL = (byte)available;
        Finish(drive.Number, available == count ? StatusOk : StatusSectorNotFound);
    }

    void Verify(DiskDrive drive)
    {
        if (drive.Media is null) { Finish(drive.Number, StatusTimeout); return; }
        Finish(drive.Number, ChsToLba(drive) is null ? StatusSectorNotFound : StatusOk);
    }

    void GetParameters(DiskDrive drive)
    {
        if (drive.IsFloppy)
        {
            Cpu.AX = 0;
            Cpu.BL = 0x04;          // unidad de 3,5" 1,44 MB
            Cpu.CH = 79;
            Cpu.CL = 18;
            Cpu.DH = 1;
            Cpu.DL = 1;             // número de disqueteras
            Cpu.ES = RomSeg;
            Cpu.DI = DisketteTable;
            SetCallerFlag(Cpu.CF, false);
            return;
        }

        var g = drive.Geometry;
        int maxCylinder = Math.Min(g.Cylinders, 1024) - 1;
        Cpu.AX = 0;
        Cpu.CH = (byte)maxCylinder;
        Cpu.CL = (byte)((g.SectorsPerTrack & 0x3F) | ((maxCylinder >> 2) & 0xC0));
        Cpu.DH = (byte)(g.Heads - 1);
        Cpu.DL = Bda8(0x75);
        SetCallerFlag(Cpu.CF, false);
    }
}
