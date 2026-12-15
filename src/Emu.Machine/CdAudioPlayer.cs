using Emu.Hardware.Audio;
using Emu.HostFs;

namespace Emu.Machine;

/// <summary>
/// Parte de audio de la unidad de CD-ROM: reproduce las pistas Red Book de la imagen (44,1 kHz, 16 bits, estéreo: lo
/// mismo que el mezclador) sin ocupar la CPU emulada, como el cable de audio que iba de la unidad a la tarjeta de sonido.
/// </summary>
public sealed class CdAudioPlayer(PcMachine machine) : IStereoSoundSource
{
    const float Amplitude = 0.6f; // como la voz de la Sound Blaster
    const int FramesPerSector = Iso9660Image.RawSectorSize / 4;

    readonly byte[] _sector = new byte[Iso9660Image.RawSectorSize];
    readonly byte[] _input = [0, 1, 2, 3], _volume = [0xFF, 0xFF, 0xFF, 0xFF];
    uint _start, _end, _position;
    int _frame;                  // siguiente muestra del sector actual
    bool _loaded, _silent;       // ya se ha leído el sector; no es de audio

    Iso9660Image? Image => machine.Redirector?.CdRomDrives.FirstOrDefault()?.Image;

    public bool IsPlaying { get; private set; }

    /// <summary>Parado con STOP a mitad: RESUME sigue por donde iba.</summary>
    public bool IsPaused { get; private set; }

    /// <summary>Dónde empezó la última reproducción (o desde dónde seguiría) y dónde acaba.</summary>
    public uint Start => _start;
    public uint End => _end;

    /// <summary>Sector por el que va el cabezal.</summary>
    public uint Position => _position;

    /// <summary>Pone al día la posición: la música avanza al mezclar.</summary>
    public void Sync() => machine.Mixer.Sync();

    public bool Play(uint start, uint count)
    {
        machine.Mixer.Sync();
        IsPlaying = IsPaused = false;
        if (Image is not { } image || image.Tracks.LastOrDefault(t => t.Start <= start) is not { IsAudio: true } || start >= image.TotalSectors) return false;
        _start = _position = start;
        _end = (uint)Math.Min((ulong)start + count, image.TotalSectors);
        _frame = 0;
        _loaded = false;
        IsPlaying = _end > _start;
        return true;
    }

    /// <summary>La primera orden de parar deja la música en pausa; la segunda olvida la posición (así lo define MSCDEX).</summary>
    public void Pause()
    {
        machine.Mixer.Sync();
        if (IsPlaying)
        {
            IsPlaying = false;
            IsPaused = true;
            _start = _position;
        }
        else
        {
            IsPaused = false;
            _start = _end = 0;
        }
    }

    public bool Resume()
    {
        machine.Mixer.Sync();
        if (!IsPaused) return false;
        IsPaused = false;
        IsPlaying = true;
        return true;
    }

    /// <summary>Mueve el cabezal sin reproducir (corta la música que hubiera).</summary>
    public void Seek(uint sector)
    {
        Stop();
        _position = sector;
    }

    /// <summary>Para del todo: cambio de disco o reinicio.</summary>
    public void Stop()
    {
        machine.Mixer.Sync();
        IsPlaying = IsPaused = false;
        _start = _end = _position = 0;
        _frame = 0;
        _loaded = false;
    }

    /// <summary>Canal de entrada y volumen de un canal de salida (0 izquierdo, 1 derecho; el 2 y el 3 no tienen altavoz).</summary>
    public (byte Input, byte Volume) Channel(int output) => (_input[output], _volume[output]);

    public void SetChannel(int output, byte input, byte volume)
    {
        machine.Mixer.Sync();
        _input[output] = input;
        _volume[output] = volume;
    }

    public void RenderStereo(Span<float> left, Span<float> right, double startMs)
    {
        if (!IsPlaying) return;
        float gainL = _volume[0] / 255f * Amplitude / 32768, gainR = _volume[1] / 255f * Amplitude / 32768;
        for (int i = 0; i < left.Length; i++)
        {
            if (!_loaded)
            {
                _silent = Image?.ReadAudio(_position, _sector) != true; // hueco entre pistas o pista de datos: silencio
                _loaded = true;
            }
            if (!_silent)
            {
                left[i] += Sample(_input[0]) * gainL;
                right[i] += Sample(_input[1]) * gainR;
            }
            if (++_frame < FramesPerSector) continue;
            _frame = 0;
            _loaded = false;
            if (++_position >= _end)
            {
                IsPlaying = false;
                return;
            }
        }
    }

    int Sample(int channel) => channel > 1 ? 0 : BitConverter.ToInt16(_sector, _frame * 4 + channel * 2);
}
