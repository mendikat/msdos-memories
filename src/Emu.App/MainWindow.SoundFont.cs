using System.IO;
using System.Windows;
using System.Windows.Input;
using Emu.App.Dialogs;
using Emu.Config;
using Emu.Hardware.Audio;
using Microsoft.Win32;

namespace Emu.App;

/// <summary>Salida de la música MIDI: el sintetizador propio con una SoundFont, o un dispositivo de Windows.</summary>
public partial class MainWindow
{
    SoundFont? _soundFont;
    string? _soundFontPath, _soundFontError;

    /// <summary>Lee la SoundFont de la configuración (si está en uso). Si no se puede, la música sigue por Windows.</summary>
    void LoadSoundFont()
    {
        _soundFontError = null;
        string? path = _config.Sound.UseSoundFont ? _config.Sound.SoundFont : null;
        if (path is null)
        {
            (_soundFont, _soundFontPath) = (null, null);
            return;
        }
        if (_soundFont != null && _soundFontPath == path) return;
        (_soundFont, _soundFontPath) = (null, null);
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            _soundFont = SoundFont.Load(path);
            _soundFontPath = path;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or OutOfMemoryException)
        {
            _soundFontError = T($"No se pudo usar {Path.GetFileName(path)}: {ex.Message}");
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    /// <summary>
    /// Conecta la MPU-401 de la máquina en marcha a la salida elegida. El sintetizador propio va al mezclador: le afecta
    /// el volumen general y sale en las grabaciones.
    /// </summary>
    void ConnectMidi()
    {
        if (_session is not { } session) return;
        var synth = _soundFont is { } font ? new SoundFontSynth(font) : null;
        IMidiOutput output = synth != null ? synth : _midi;
        session.Runner.Post(m =>
        {
            _midi.Silence();
            m.Mixer.Sync();
            m.Mixer.External = synth;
            m.Mpu401.Output = output;
        });
    }

    void ChooseSoundFont()
    {
        var dialog = new OpenFileDialog
        {
            Title = T("Elegir una SoundFont"),
            Filter = T("SoundFont (*.sf2)|*.sf2|Todos (*.*)|*.*"),
        };
        if (_config.Sound.SoundFont is { } last && Path.GetDirectoryName(last) is { } folder && Directory.Exists(folder))
            dialog.InitialDirectory = folder;
        if (dialog.ShowDialog(this) == true) SetSoundFont(dialog.FileName);
    }

    void SetSoundFont(string path)
    {
        var (oldPath, oldUse) = (_config.Sound.SoundFont, _config.Sound.UseSoundFont);
        (_config.Sound.SoundFont, _config.Sound.UseSoundFont) = (path, true);
        LoadSoundFont();
        if (_soundFontError is { } error)
        {
            (_config.Sound.SoundFont, _config.Sound.UseSoundFont) = (oldPath, oldUse);
            LoadSoundFont();
            MessageDialog.Show(this, error, "SoundFont", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        ConfigStore.Save(_config, _configPath);
        ConnectMidi();
        ShowOsd(_soundFont!.Name is { Length: > 0 } name ? $"SoundFont: {name}" : $"SoundFont: {Path.GetFileName(path)}");
    }
}
