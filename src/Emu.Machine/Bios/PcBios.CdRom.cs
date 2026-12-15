using Emu.HostFs;

namespace Emu.Machine.Bios;

/// <summary>
/// CD-ROM al estilo MSCDEX: la unidad de CD es una unidad del redirector de red (como hace el MSCDEX real) respaldada
/// por una imagen ISO, y aquí se atiende la API de MSCDEX (INT 2Fh AX=15xxh) que usan los programas para saber si hay
/// CD y leer sectores, más un controlador de dispositivo "MSCD001" en la ROM para quien hable con él directamente.
/// No hace falta cargar nada en CONFIG.SYS ni AUTOEXEC.BAT. Las pistas de audio suenan en <see cref="CdAudioPlayer"/>.
/// </summary>
public sealed partial class PcBios
{
    const byte CdErrorInvalidDrive = 0x0F, CdErrorNotReady = 0x15;
    const ushort DeviceDone = 0x0100, DeviceBusy = 0x0200, DeviceError = 0x8000,
                 DeviceNotReady = 0x02, DeviceUnknownCommand = 0x03, DeviceSeekError = 0x06, DeviceSectorNotFound = 0x08;

    ushort _cdDeviceHeader;
    uint _cdRequest;

    void BuildCdRom()
    {
        ushort strategy = Emit([.. Trap(Register(CdStrategy)), 0xCB]);   // RETF
        ushort interrupt = Emit([.. Trap(Register(CdInterrupt)), 0xCB]);
        _cdDeviceHeader = Emit([
            0xFF, 0xFF, 0xFF, 0xFF,                     // siguiente controlador
            0x00, 0xC8,                                 // carácter, IOCTL, apertura/cierre
            (byte)strategy, (byte)(strategy >> 8),
            (byte)interrupt, (byte)(interrupt >> 8),
            .. "MSCD001 "u8,
            0x00, 0x00,                                 // reservado
            0x00,                                       // letra de unidad (la pone MSCDEX)
            0x01,                                       // una unidad
        ]);
    }

    HostDrive? CdDrive => _m.Redirector?.CdRomDrives.FirstOrDefault();

    /// <summary>INT 2Fh AH=15h. Null si no hay CD-ROM (se encadena); 0 si ha ido bien; si no, código de error.</summary>
    int? CdRomFunction()
    {
        var cd = CdDrive;
        if (cd is null) return null;
        int index = cd.DriveIndex;
        bool rightDrive = Cpu.CX == index;
        uint buffer = Linear(Cpu.ES, Cpu.BX);
        switch (Cpu.AL)
        {
            case 0x00: // instalación: número de unidades y la primera
                Cpu.BX = 1;
                Cpu.CX = (ushort)index;
                return 0;
            case 0x01: // lista de dispositivos: subunidad + puntero a la cabecera
                Mem.Write8(buffer, 0);
                Mem.Write16(buffer + 1, _cdDeviceHeader);
                Mem.Write16(buffer + 3, RomSeg);
                return 0;
            case 0x02: case 0x03: case 0x04: // ficheros de copyright, resumen y bibliografía
            {
                if (!rightDrive) return CdErrorInvalidDrive;
                if (cd.Image is not { } image) return CdErrorNotReady;
                string name = Cpu.AL switch { 0x02 => image.CopyrightFile, 0x03 => image.AbstractFile, _ => image.BibliographicFile };
                for (int i = 0; i < 38; i++) Mem.Write8(buffer + (uint)i, i < name.Length ? (byte)name[i] : (byte)0);
                return 0;
            }
            case 0x05: // descriptor de volumen número DX
            {
                if (!rightDrive) return CdErrorInvalidDrive;
                if (cd.Image is not { } image) return CdErrorNotReady;
                var sector = new byte[Iso9660Image.SectorSize];
                if (!image.ReadSector(16u + Cpu.DX, sector)) return CdErrorNotReady;
                WriteBlock(buffer, sector);
                Cpu.AX = sector[0] == 0xFF ? (ushort)0xFF : sector[0];
                return 0;
            }
            case 0x08: // lectura absoluta: DX sectores desde SI:DI
            {
                if (!rightDrive) return CdErrorInvalidDrive;
                if (cd.Image is not { } image) return CdErrorNotReady;
                return ReadCdSectors(image, (uint)(Cpu.SI << 16 | Cpu.DI), Cpu.DX, buffer) ? 0 : CdErrorNotReady;
            }
            case 0x09: // escritura absoluta: un CD no se escribe
                return rightDrive ? 0x05 : CdErrorInvalidDrive;
            case 0x0B: // ¿es un CD-ROM esta unidad?
                Cpu.AX = rightDrive ? (ushort)0x5AD8 : (ushort)0;
                Cpu.BX = 0xADAD;
                return 0;
            case 0x0C: // versión 2.23
                Cpu.BX = 0x0217;
                return 0;
            case 0x0D: // letras de las unidades de CD
                Mem.Write8(buffer, (byte)index);
                return 0;
            case 0x0E: // preferencia de descriptor de volumen: el principal
                if (Cpu.BX == 0) Cpu.DX = 0x0100;
                return 0;
            case 0x10: // petición al controlador
                if (!rightDrive) return CdErrorInvalidDrive;
                DeviceRequest(cd, buffer);
                return 0;
            default:
                return 0x01; // función no válida
        }
    }

    bool ReadCdSectors(Iso9660Image image, uint start, int count, uint address, bool raw = false)
    {
        var sector = new byte[raw ? Iso9660Image.RawSectorSize : Iso9660Image.SectorSize];
        for (int i = 0; i < count; i++)
        {
            if (!(raw ? image.ReadRaw(start + (uint)i, sector) : image.ReadSector(start + (uint)i, sector))) return false;
            WriteBlock(address + (uint)(i * sector.Length), sector);
        }
        return true;
    }

    void WriteBlock(uint address, ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length; i++) Mem.Write8(address + (uint)i, data[i]);
    }

    void CdStrategy() => _cdRequest = Linear(Cpu.ES, Cpu.BX);

    void CdInterrupt()
    {
        if (CdDrive is { } cd && _cdRequest != 0) DeviceRequest(cd, _cdRequest);
    }

    /// <summary>Petición de controlador de dispositivo de CD-ROM (cabecera estándar + órdenes de MSCDEX).</summary>
    void DeviceRequest(HostDrive cd, uint r)
    {
        byte command = Mem.Read8(r + 2);
        var image = cd.Image;
        ushort status = DeviceDone;
        switch (command)
        {
            case 0x03: // IOCTL de entrada
                status = IoctlInput(cd, Far(r + 14));
                break;
            case 0x0C: // IOCTL de salida
                IoctlOutput(Far(r + 14));
                break;
            case 0x0D: case 0x0E: // abrir, cerrar
                break;
            case 0x80: case 0x82: // lectura larga (y lectura anticipada)
            {
                if (image is null) { status = DeviceDone | DeviceError | DeviceNotReady; break; }
                uint start = Mem.Read32(r + 20);
                if (Mem.Read8(r + 13) == 1) start = MsfToSector(start); // direccionamiento Red Book
                int count = Mem.Read16(r + 18);
                if (command == 0x80 && !ReadCdSectors(image, start, count, Far(r + 14), raw: Mem.Read8(r + 24) == 1))
                    status = (ushort)(DeviceDone | DeviceError | (image.HasAudio ? DeviceSectorNotFound : DeviceNotReady));
                break;
            }
            case 0x83: // buscar
                if (image is null) { status = DeviceDone | DeviceError | DeviceNotReady; break; }
                _m.CdAudio.Seek(Mem.Read8(r + 13) == 1 ? MsfToSector(Mem.Read32(r + 20)) : Mem.Read32(r + 20));
                break;
            case 0x84: // reproducir audio: desde r+14, r+18 sectores
            {
                if (image is null) { status = DeviceDone | DeviceError | DeviceNotReady; break; }
                uint start = Mem.Read32(r + 14);
                if (Mem.Read8(r + 13) == 1) start = MsfToSector(start);
                if (!_m.CdAudio.Play(start, Mem.Read32(r + 18))) status = DeviceDone | DeviceError | DeviceSeekError;
                break;
            }
            case 0x85: // parar (pausa)
                _m.CdAudio.Pause();
                break;
            case 0x88: // reanudar
                if (!_m.CdAudio.Resume()) status = DeviceDone | DeviceError | DeviceSeekError;
                break;
            default:
                status = DeviceDone | DeviceError | DeviceUnknownCommand;
                break;
        }
        if (_m.CdAudio.IsPlaying) status |= DeviceBusy; // así saben los programas si la música ha acabado
        Mem.Write16(r + 3, status);
    }

    void IoctlOutput(uint cb)
    {
        switch (Mem.Read8(cb))
        {
            case 0x02: // reiniciar la unidad
                _m.CdAudio.Stop();
                break;
            case 0x03: // canales de audio: entrada y volumen de cada salida
                for (uint i = 0; i < 4; i++) _m.CdAudio.SetChannel((int)i, Mem.Read8(cb + 1 + i * 2), Mem.Read8(cb + 2 + i * 2));
                break;
        }
    }

    ushort IoctlInput(HostDrive cd, uint cb)
    {
        var image = cd.Image;
        var audio = _m.CdAudio;
        audio.Sync();
        switch (Mem.Read8(cb))
        {
            case 0x00: // dirección de la cabecera del controlador
                Mem.Write16(cb + 1, _cdDeviceHeader);
                Mem.Write16(cb + 3, RomSeg);
                break;
            case 0x01: // posición del cabezal
                Mem.Write32(cb + 2, Mem.Read8(cb + 1) == 1 ? SectorToMsf(audio.Position) : audio.Position);
                break;
            case 0x04: // canales de audio
                for (uint i = 0; i < 4; i++)
                {
                    var (input, volume) = audio.Channel((int)i);
                    Mem.Write8(cb + 1 + i * 2, input);
                    Mem.Write8(cb + 2 + i * 2, volume);
                }
                break;
            case 0x06: // estado: puerta cerrada, lectura cocinada y cruda, datos y audio, volumen ajustable, HSG y Red Book; bit 11 = sin disco
                Mem.Write32(cb + 1, 0x0314u | (image is null ? 0x0800u : 0));
                break;
            case 0x07: // tamaño de sector
                Mem.Write16(cb + 2, (ushort)(Mem.Read8(cb + 1) == 1 ? Iso9660Image.RawSectorSize : Iso9660Image.SectorSize));
                break;
            case 0x08: // tamaño del volumen
                Mem.Write32(cb + 1, image?.TotalSectors ?? 0);
                break;
            case 0x09: // ¿ha cambiado el disco? 1 = no, FFh = sí
                Mem.Write8(cb + 1, cd.MediaChanged ? (byte)0xFF : (byte)1);
                cd.MediaChanged = false;
                break;
            case 0x0A: // información del disco: primera y última pista, y el final
                if (image is null) return DeviceDone | DeviceError | DeviceNotReady;
                Mem.Write8(cb + 1, (byte)image.Tracks[0].Number);
                Mem.Write8(cb + 2, (byte)image.Tracks[^1].Number);
                Mem.Write32(cb + 3, SectorToMsf(image.TotalSectors));
                break;
            case 0x0B: // información de una pista: dónde empieza y si es de datos
            {
                if (image is null) return DeviceDone | DeviceError | DeviceNotReady;
                int number = Mem.Read8(cb + 1);
                if (image.Tracks.FirstOrDefault(t => t.Number == number) is not { } track) return DeviceDone | DeviceError | DeviceSectorNotFound;
                Mem.Write32(cb + 2, SectorToMsf(track.Start));
                Mem.Write8(cb + 6, track.IsAudio ? (byte)0 : (byte)0x40);
                break;
            }
            case 0x0C: // canal Q: pista y tiempos por los que va el cabezal
            {
                if (image is null) return DeviceDone | DeviceError | DeviceNotReady;
                uint position = audio.Position;
                var track = image.Tracks.LastOrDefault(t => t.Start <= position) ?? image.Tracks[0];
                uint inTrack = position >= track.Start ? position - track.Start : 0, absolute = position + 150;
                Mem.Write8(cb + 1, track.IsAudio ? (byte)0x01 : (byte)0x41);
                Mem.Write8(cb + 2, (byte)(track.Number / 10 << 4 | track.Number % 10)); // en BCD; los tiempos, en binario
                Mem.Write8(cb + 3, 1);
                Mem.Write8(cb + 4, (byte)(inTrack / (75 * 60)));
                Mem.Write8(cb + 5, (byte)(inTrack / 75 % 60));
                Mem.Write8(cb + 6, (byte)(inTrack % 75));
                Mem.Write8(cb + 7, 0);
                Mem.Write8(cb + 8, (byte)(absolute / (75 * 60)));
                Mem.Write8(cb + 9, (byte)(absolute / 75 % 60));
                Mem.Write8(cb + 10, (byte)(absolute % 75));
                break;
            }
            case 0x0F: // estado del audio: en pausa o no, y el tramo de la última reproducción (o de la próxima reanudación)
            {
                bool any = audio.End != 0;
                Mem.Write16(cb + 1, audio.IsPaused ? (ushort)1 : (ushort)0);
                Mem.Write32(cb + 3, any ? SectorToMsf(audio.Start) : 0);
                Mem.Write32(cb + 7, any ? SectorToMsf(audio.End) : 0);
                break;
            }
            default:
                break;
        }
        return DeviceDone;
    }

    /// <summary>Dirección Red Book (marco, segundo, minuto en los bytes bajos) de un sector lógico (+2 s de pregap).</summary>
    static uint SectorToMsf(uint sector)
    {
        uint frames = sector + 150;
        return (frames / (75 * 60)) << 16 | (frames / 75 % 60) << 8 | frames % 75;
    }

    static uint MsfToSector(uint msf)
    {
        uint frames = ((msf >> 16) & 0xFF) * 75 * 60 + ((msf >> 8) & 0xFF) * 75 + (msf & 0xFF);
        return frames >= 150 ? frames - 150 : 0;
    }

    uint Far(uint at) => Linear(Mem.Read16(at + 2), Mem.Read16(at));
}
