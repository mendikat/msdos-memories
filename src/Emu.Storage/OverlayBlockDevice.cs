using System.Buffers.Binary;
using System.Text;

namespace Emu.Storage;

/// <summary>
/// Copia en escritura: lee de la imagen base y guarda los sectores modificados aparte.
/// Con <c>overlayPath</c> los cambios persisten en un fichero; con null viven solo en memoria.
/// <para>
/// Formato del fichero: cabecera "MDMOVL01" + nº de sectores de la base (int64),
/// seguida de registros [LBA int64][512 bytes]. Un sector se reescribe en su sitio.
/// </para>
/// </summary>
public sealed class OverlayBlockDevice : IBlockDevice
{
    const int SectorSize = IBlockDevice.SectorSize;
    static readonly byte[] Magic = Encoding.ASCII.GetBytes("MDMOVL01");
    const int HeaderSize = 16;
    const int RecordSize = 8 + SectorSize;

    readonly IBlockDevice _base;
    readonly FileStream? _file;
    readonly Dictionary<long, long> _fileIndex = new();      // LBA → posición de los datos en el fichero
    readonly Dictionary<long, byte[]> _memory = new();       // modo descarte

    public OverlayBlockDevice(IBlockDevice baseDevice, string? overlayPath)
    {
        _base = baseDevice;
        if (overlayPath is null) return;

        _file = new FileStream(overlayPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        if (_file.Length == 0)
        {
            Span<byte> header = stackalloc byte[HeaderSize];
            Magic.CopyTo(header);
            BinaryPrimitives.WriteInt64LittleEndian(header[8..], _base.SectorCount);
            _file.Write(header);
            _file.Flush();
        }
        else
        {
            try
            {
                LoadIndex(overlayPath);
            }
            catch
            {
                _file.Dispose();
                throw;
            }
        }
    }

    public string Name => _base.Name + (_file is null ? " (cambios en memoria)" : " (overlay)");
    public long SectorCount => _base.SectorCount;
    public bool IsReadOnly => false;

    /// <summary>Sectores modificados respecto a la imagen base.</summary>
    public int ModifiedSectors => _file is null ? _memory.Count : _fileIndex.Count;

    void LoadIndex(string path)
    {
        var header = new byte[HeaderSize];
        _file!.Position = 0;
        _file.ReadExactly(header);
        if (!header.AsSpan(0, 8).SequenceEqual(Magic))
            throw new InvalidDataException(T($"{path} no es un fichero overlay válido."));
        long baseSectors = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8));
        if (baseSectors != _base.SectorCount)
            throw new InvalidDataException(
                T($"{path} se creó para una imagen de {baseSectors} sectores y la actual tiene {_base.SectorCount}. Bórralo o restaura la imagen."));

        long records = (_file.Length - HeaderSize) / RecordSize;
        Span<byte> lbaBytes = stackalloc byte[8];
        for (long i = 0; i < records; i++)
        {
            long pos = HeaderSize + i * RecordSize;
            _file.Position = pos;
            _file.ReadExactly(lbaBytes);
            _fileIndex[BinaryPrimitives.ReadInt64LittleEndian(lbaBytes)] = pos + 8;
        }
    }

    public void Read(long lba, Span<byte> buffer)
    {
        for (int i = 0; i < buffer.Length / SectorSize; i++)
        {
            long sector = lba + i;
            var dest = buffer.Slice(i * SectorSize, SectorSize);
            if (_file != null && _fileIndex.TryGetValue(sector, out long pos))
            {
                _file.Position = pos;
                _file.ReadExactly(dest);
            }
            else if (_file is null && _memory.TryGetValue(sector, out var data))
            {
                data.CopyTo(dest);
            }
            else
            {
                _base.Read(sector, dest);
            }
        }
    }

    public void Write(long lba, ReadOnlySpan<byte> buffer)
    {
        if (lba < 0 || lba + buffer.Length / SectorSize > SectorCount)
            throw new ArgumentOutOfRangeException(nameof(lba));

        Span<byte> lbaBytes = stackalloc byte[8];
        for (int i = 0; i < buffer.Length / SectorSize; i++)
        {
            long sector = lba + i;
            var src = buffer.Slice(i * SectorSize, SectorSize);
            if (_file is null)
            {
                _memory[sector] = src.ToArray();
                continue;
            }

            if (!_fileIndex.TryGetValue(sector, out long pos))
            {
                long recordPos = _file.Length;
                _file.Position = recordPos;
                BinaryPrimitives.WriteInt64LittleEndian(lbaBytes, sector);
                _file.Write(lbaBytes);
                pos = recordPos + 8;
                _fileIndex[sector] = pos;
            }
            _file.Position = pos;
            _file.Write(src);
        }
    }

    public void Flush() => _file?.Flush();

    /// <summary>Los sectores modificados con su contenido, por orden de LBA (para las instantáneas).</summary>
    public List<(long Lba, byte[] Data)> ExportChanges()
    {
        var result = new List<(long, byte[])>();
        var sectors = _file is null ? _memory.Keys.ToList() : _fileIndex.Keys.ToList();
        sectors.Sort();
        foreach (long lba in sectors)
        {
            var data = new byte[SectorSize];
            Read(lba, data);
            result.Add((lba, data));
        }
        return result;
    }

    /// <summary>
    /// Sustituye todos los cambios por los dados (al cargar una instantánea, el disco vuelve a como estaba entonces).
    /// </summary>
    public void ImportChanges(IEnumerable<(long Lba, byte[] Data)> changes)
    {
        _memory.Clear();
        _fileIndex.Clear();
        _file?.SetLength(HeaderSize);
        foreach (var (lba, data) in changes) Write(lba, data);
        _file?.Flush();
    }

    public void Dispose()
    {
        _file?.Dispose();
        _base.Dispose();
    }
}
