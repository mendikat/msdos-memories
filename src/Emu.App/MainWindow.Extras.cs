using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Emu.App.Dialogs;
using Emu.Config;
using Emu.Hardware.Audio;
using Emu.Machine.Printing;

namespace Emu.App;

/// <summary>Varias copias de la salida del mezclador a la vez (grabación de sonido y de vídeo).</summary>
sealed class TapSet : IAudioTap
{
    volatile IAudioTap[] _taps = [];

    public void Add(IAudioTap tap) => _taps = [.. _taps, tap];

    public void Remove(IAudioTap tap) => _taps = [.. _taps.Where(t => !ReferenceEquals(t, tap))];

    public void Write(ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        foreach (var tap in _taps) tap.Write(left, right);
    }
}

// Atajos Ctrl+Alt+F1-F10, avisos en pantalla, capturas y grabación, filtros de imagen, velocidad, puertos, mando e
// instantáneas rápidas.
public partial class MainWindow
{
    const int VK_F1 = 0x70, VK_F2 = 0x71, VK_F3 = 0x72, VK_F5 = 0x74, VK_F6 = 0x75, VK_F7 = 0x76, VK_F8 = 0x77,
        VK_F9 = 0x78, VK_F10 = 0x79;

    static readonly int[] ThrottleSteps = [100, 75, 50, 25, 10, 0];

    readonly Gamepad _gamepad = new();
    readonly HashSet<int> _hotkeysDown = [];
    readonly DispatcherTimer _osdTimer = new() { Interval = TimeSpan.FromSeconds(2.5) };
    TapSet _taps = new();
    WavRecorder? _wav;
    AviRecorder? _avi;
    double _throttle = 1;
    uint[] _scaled = [];
    int _scanlineRows;

    #region Atajos y avisos

    /// <summary>
    /// Ctrl+Alt+F1-F10: los atajos del emulador. No llegan a DOS (ni al pulsarlos ni al soltarlos). Devuelve true si
    /// la tecla era un atajo.
    /// </summary>
    bool HandleHotkey(bool down, int vk, IntPtr lParam)
    {
        if (vk is < VK_F1 or > VK_F10) return false;
        if (!down)
        {
            if (!_hotkeysDown.Remove(vk)) return false;
            if (vk == VK_F10) SetFastForward(false);
            return true;
        }
        var ctrlAlt = System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Alt;
        if ((System.Windows.Input.Keyboard.Modifiers & ctrlAlt) != ctrlAlt) return false;
        _hotkeysDown.Add(vk);
        if ((lParam.ToInt64() & 0x40000000) != 0) return true; // repetición automática
        switch (vk)
        {
            case VK_F1: SetThrottle(100); break;
            case VK_F2: SetThrottle((ThrottlePercent - 1) / 10 * 10); break;      // a la decena de abajo
            case VK_F3: SetThrottle(ThrottlePercent / 10 * 10 + 10); break;       // a la decena de arriba
            case VK_F5: _ = QuickSave(); break;
            case VK_F6: TakeScreenshot(); break;
            case VK_F7: ToggleAudioRecording(); break;
            case VK_F8: ToggleVideoRecording(); break;
            case VK_F9: QuickLoad(); break;
            case VK_F10: SetFastForward(true); break;
        }
        return true;
    }

    /// <summary>Aviso breve abajo a la izquierda de la pantalla.</summary>
    void ShowOsd(string text)
    {
        if (_osdTimer.Tag is null)
        {
            _osdTimer.Tag = true;
            _osdTimer.Tick += (_, _) => { OsdBox.Visibility = Visibility.Collapsed; _osdTimer.Stop(); };
        }
        OsdText.Text = text;
        OsdBox.Visibility = Visibility.Visible;
        _osdTimer.Stop();
        _osdTimer.Start();
    }

    #endregion

    #region Sesión

    /// <summary>Conecta a la máquina recién encendida lo que vive en la interfaz (freno, grabación, impresora).</summary>
    void AttachSession()
    {
        if (_session is not { } session) return;
        session.Runner.Throttle = _throttle;
        var taps = _taps = new TapSet();
        var format = ToPrintFormat(_config.Ports.PrintOutput); // una instantánea trae el formato de cuando se guardó
        session.Runner.Post(m =>
        {
            m.Mixer.Tap = taps;
            if (m.Printer != null) m.Printer.Format = format;
        });
        if (session.Machine.Printer is { } printer)
            printer.JobSaved += result => Dispatcher.BeginInvoke(() =>
            {
                string text = result.StartsWith("Error", StringComparison.Ordinal) ? result : T($"Impresión guardada: {Path.GetFileName(result)}");
                ShowOsd(text);
                ValidationStatus.Text = text;
            });
    }

    /// <summary>Antes de apagar: se cierran las grabaciones y se sueltan las teclas del mando.</summary>
    void DetachSession()
    {
        StopAudioRecording();
        StopVideoRecording();
        _gamepad.ReleaseKeys(_session?.Machine);
        if (_session != null) _session.Runner.FastForward = false;
        _audio.Muted = _config.Machine.Muted;
    }

    /// <summary>Tras dibujar cada fotograma: el mando y la grabación de vídeo.</summary>
    void AfterFrame()
    {
        if (_session is null) return;
        _gamepad.Poll(_session.Machine, _config.Input, IsActive && !IsMenuOpen());
        _avi?.AddFrame(_renderer.Pixels, _renderer.Width, _renderer.Height);
    }

    #endregion

    #region Filtros de imagen

    /// <summary>Copia el fotograma al mapa de bits de la pantalla, ampliado a un múltiplo entero si el filtro lo pide.</summary>
    void PresentFrame()
    {
        int w = _renderer.Width, h = _renderer.Height;
        var filter = _config.Display.Filter;
        int kx = 1, ky = 1;
        if (filter == ScreenFilter.SharpSmooth && PresentationSource.FromVisual(ScreenGrid) is { } source)
        {
            // Múltiplo entero que llega al tamaño en pantalla; el último paso lo suaviza WPF (sin píxeles desiguales)
            var bounds = ScreenGrid.TransformToAncestor(this).TransformBounds(new Rect(0, 0, ScreenGrid.ActualWidth, ScreenGrid.ActualHeight));
            var toDevice = source.CompositionTarget.TransformToDevice;
            kx = Math.Clamp((int)Math.Ceiling(bounds.Width * toDevice.M11 / w), 1, 4);
            ky = Math.Clamp((int)Math.Ceiling(bounds.Height * toDevice.M22 / h), 1, 4);
        }
        int bw = w * kx, bh = h * ky;
        if (_bitmap is null || _bitmap.PixelWidth != bw || _bitmap.PixelHeight != bh)
        {
            _bitmap = new WriteableBitmap(bw, bh, 96, 96, PixelFormats.Bgra32, null);
            ScreenImage.Source = _bitmap;
        }
        if (kx == 1 && ky == 1)
            _bitmap.WritePixels(new Int32Rect(0, 0, w, h), _renderer.Pixels, w * 4, 0);
        else
        {
            if (_scaled.Length != bw * bh) _scaled = new uint[bw * bh];
            var src = _renderer.Pixels;
            for (int y = 0; y < h; y++)
            {
                int row = y * ky * bw;
                for (int x = 0; x < w; x++)
                {
                    uint p = src[y * w + x];
                    for (int i = 0; i < kx; i++) _scaled[row + x * kx + i] = p;
                }
                for (int r = 1; r < ky; r++) Array.Copy(_scaled, row, _scaled, row + r * bw, bw);
            }
            _bitmap.WritePixels(new Int32Rect(0, 0, bw, bh), _scaled, bw * 4, 0);
        }
        if (filter == ScreenFilter.Crt && h != _scanlineRows) UpdateScanlines(h);
    }

    /// <summary>Aplica el filtro elegido: escalado nítido o suave, y las capas del CRT.</summary>
    void ApplyFilter()
    {
        var filter = _config.Display.Filter;
        RenderOptions.SetBitmapScalingMode(ScreenImage, filter == ScreenFilter.Sharp ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.Linear);
        VignetteOverlay.Visibility = filter == ScreenFilter.Crt ? Visibility.Visible : Visibility.Collapsed;
        _scanlineRows = 0;
        if (filter == ScreenFilter.Crt && _renderer.Height > 0) UpdateScanlines(_renderer.Height);
        else ScanlineOverlay.Visibility = Visibility.Collapsed;
        _bitmap = null; // el tamaño del mapa de bits depende del filtro
    }

    /// <summary>Una línea oscura entre cada dos líneas de la imagen (como el barrido de un monitor de la época).</summary>
    void UpdateScanlines(int rows)
    {
        _scanlineRows = rows;
        if (rows > 600)
        {
            ScanlineOverlay.Visibility = Visibility.Collapsed; // con tantas líneas no se distinguen
            return;
        }
        double pitch = ScreenGrid.Height / rows;
        var drawing = new GeometryDrawing(new SolidColorBrush(Color.FromArgb(0x60, 0, 0, 0)), null,
            new RectangleGeometry(new Rect(0, pitch * 0.55, 1, pitch * 0.45)));
        var brush = new DrawingBrush(new DrawingGroup { Children = { new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 1, pitch))), drawing } })
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, ScreenGrid.Width, pitch),
            ViewportUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.Fill,
        };
        brush.Freeze();
        ScanlineOverlay.Fill = brush;
        ScanlineOverlay.Visibility = Visibility.Visible;
    }

    static readonly (ScreenFilter Filter, string Name)[] FilterNames =
    [
        (ScreenFilter.Sharp, N("Nítido: píxeles tal cual")),
        (ScreenFilter.SharpSmooth, N("Nítido uniforme: todos los píxeles del mismo tamaño, bordes suaves")),
        (ScreenFilter.Smooth, N("Suavizado")),
        (ScreenFilter.Crt, N("Monitor CRT: líneas de barrido y viñeta")),
    ];

    void SetFilter(ScreenFilter filter)
    {
        _config.Display.Filter = filter;
        ConfigStore.Save(_config, _configPath);
        ApplyFilter();
    }

    /// <summary>Final del menú Pantalla: filtro de imagen, captura y grabación de vídeo.</summary>
    void AddDisplayExtras()
    {
        DisplayMenu.Items.Add(new Separator());
        var current = T(FilterNames.First(f => f.Filter == _config.Display.Filter).Name).Split(':')[0];
        var filters = new MenuItem { Header = T($"_Filtro de imagen: {current}"), Icon = Glyph("", "IconMagenta") };
        foreach (var (filter, name) in FilterNames)
            AddChoice(filters, T(name), _config.Display.Filter == filter, () => SetFilter(filter));
        DisplayMenu.Items.Add(filters);

        DisplayMenu.Items.Add(new Separator());
        var shot = new MenuItem { Header = T("Guardar una _captura (PNG)"), InputGestureText = "Ctrl+Alt+F6", Icon = Glyph("", "IconMagenta"), IsEnabled = _session != null };
        shot.Click += Screenshot_Click;
        DisplayMenu.Items.Add(shot);
        var video = new MenuItem
        {
            Header = _avi is null ? T("Grabar _vídeo (AVI con sonido)") : T("Dejar de grabar el _vídeo"),
            InputGestureText = "Ctrl+Alt+F8",
            Icon = Glyph(_avi is null ? "" : "", "IconRed"),
            IsEnabled = _session != null,
        };
        video.Click += RecordVideo_Click;
        DisplayMenu.Items.Add(video);
        var folder = new MenuItem { Header = T("Abrir la carpeta de capturas"), Icon = Glyph("", "IconYellow") };
        folder.Click += (_, _) => OpenFolder(_config.Capture.ResolveFolder(Environment.SpecialFolder.MyPictures));
        DisplayMenu.Items.Add(folder);
    }

    #endregion

    #region Capturas y grabación

    string CaptureStem => $"{(_config.Active?.DisplayName is { Length: > 0 } name ? name : _config.ActiveProfile)} {DateTime.Now:yyyy-MM-dd HH.mm.ss}"
        .Replace(':', '.');

    void Screenshot_Click(object sender, RoutedEventArgs e) => TakeScreenshot();

    void RecordVideo_Click(object sender, RoutedEventArgs e) => ToggleVideoRecording();

    void TakeScreenshot()
    {
        if (_session is null || _renderer.Width == 0) return;
        try
        {
            var png = Screenshots.Png(Screenshots.ToBitmap(_renderer.Pixels, _renderer.Width, _renderer.Height));
            string path = Screenshots.UniquePath(_config.Capture.ResolveFolder(Environment.SpecialFolder.MyPictures), CaptureStem, ".png");
            File.WriteAllBytes(path, png);
            ShowOsd(T($"Captura guardada: {Path.GetFileName(path)}"));
            ValidationStatus.Text = T($"Captura guardada en {path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowOsd(T($"No se pudo guardar la captura: {ex.Message}"));
        }
    }

    MenuItem RecordAudioItem()
    {
        var item = new MenuItem
        {
            Header = _wav is null ? T("_Grabar el sonido (WAV)") : T("Dejar de _grabar el sonido"),
            InputGestureText = "Ctrl+Alt+F7",
            Icon = Glyph(_wav is null ? "" : "", "IconRed"),
            IsEnabled = _session != null,
        };
        item.Click += (_, _) => ToggleAudioRecording();
        return item;
    }

    void ToggleAudioRecording()
    {
        if (_wav != null) { StopAudioRecording(); return; }
        if (_session is null) return;
        try
        {
            string path = Screenshots.UniquePath(_config.Capture.ResolveFolder(Environment.SpecialFolder.MyMusic), CaptureStem, ".wav");
            _wav = new WavRecorder(path);
            _taps.Add(_wav);
            ShowOsd(T("● Grabando el sonido (Ctrl+Alt+F7 para parar)"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowOsd(T($"No se pudo grabar: {ex.Message}"));
        }
        UpdateRecordStatus();
    }

    void StopAudioRecording()
    {
        if (_wav is not { } wav) return;
        _wav = null;
        _taps.Remove(wav);
        wav.Dispose();
        ShowOsd(T($"Sonido guardado: {Path.GetFileName(wav.Path)} ({wav.Duration:mm\\:ss})"));
        ValidationStatus.Text = T($"Sonido guardado en {wav.Path}");
        UpdateRecordStatus();
    }

    void ToggleVideoRecording()
    {
        if (_avi != null) { StopVideoRecording(); return; }
        if (_session is null) return;
        try
        {
            _avi = new AviRecorder(_config.Capture.ResolveFolder(Environment.SpecialFolder.MyVideos), CaptureStem, _renderer.Width);
            _taps.Add(_avi);
            ShowOsd(T("● Grabando vídeo (Ctrl+Alt+F8 para parar)"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowOsd(T($"No se pudo grabar: {ex.Message}"));
        }
        UpdateRecordStatus();
    }

    void StopVideoRecording()
    {
        if (_avi is not { } avi) return;
        _avi = null;
        _taps.Remove(avi);
        avi.Dispose();
        ShowOsd(T($"Vídeo guardado: {Path.GetFileName(avi.Path)} ({avi.Duration:mm\\:ss})"));
        ValidationStatus.Text = T($"Vídeo guardado en {avi.Path}");
        UpdateRecordStatus();
    }

    void UpdateRecordStatus()
    {
        var parts = new List<string>();
        if (_avi != null) parts.Add(T($"vídeo {_avi.Duration:mm\\:ss}"));
        if (_wav != null) parts.Add(T($"sonido {_wav.Duration:mm\\:ss}"));
        RecordStatusItem.Visibility = parts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RecordStatus.Text = T("Grabando ") + string.Join(T(" y "), parts);
        RecordText.Text = _avi is null ? T("Grabar") : T("Parar");
        RecordGlyph.Text = _avi is null ? "" : "";
    }

    static void OpenFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
    }

    #endregion

    #region Velocidad

    /// <summary>Velocidad de la CPU en % enteros (0-100). Mueve también el deslizador de la barra.</summary>
    void SetThrottle(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        _throttle = percent / 100.0;
        if (_session != null) _session.Runner.Throttle = _throttle;
        SpeedText.Text = $"{percent} %";
        if ((int)SpeedSlider.Value != percent) SpeedSlider.Value = percent; // vuelve aquí por ValueChanged, sin efecto
        ShowOsd(percent switch
        {
            100 => T("CPU a toda velocidad"),
            0 => T("CPU parada al 0 % (el reloj sigue)"),
            _ => T($"CPU al {percent} %"),
        });
        RefreshStatus();
    }

    int ThrottlePercent => (int)Math.Round(_throttle * 100);

    void SpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return; // valor inicial del XAML
        int percent = (int)Math.Round(e.NewValue);
        if (percent != ThrottlePercent) SetThrottle(percent);
    }

    void SetFastForward(bool on)
    {
        if (_session is null || _session.Runner.FastForward == on) return;
        _session.Runner.FastForward = on;
        _audio.Muted = on || _config.Machine.Muted; // a más velocidad el sonido sería ruido
        if (on) ShowOsd(T("Avance rápido »"));
        RefreshStatus();
    }

    /// <summary>Freno o avance rápido, para la barra de estado.</summary>
    string SpeedNote()
    {
        UpdateRecordStatus();
        if (_session is null) return "";
        if (_session.Runner.FastForward) return T($" · avance rápido ×{_session.Runner.TimeRate:F1}");
        return ThrottlePercent < 100 ? T($" · CPU al {ThrottlePercent} %") : "";
    }

    void SpeedMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (!OpenedItself(sender, e)) return;
        SpeedMenu.Items.Clear();
        foreach (int step in ThrottleSteps)
            AddChoice(SpeedMenu, step == 100 ? T("Toda la velocidad configurada (100 %)") : T($"CPU al {step} %"),
                step == ThrottlePercent, () => SetThrottle(step));
        SpeedMenu.Items.Add(new MenuItem { Header = T("Cualquier otro valor: el deslizador de la barra de herramientas"), IsEnabled = false });
        SpeedMenu.Items.Add(new Separator());
        var fast = new MenuItem
        {
            Header = T("_Avance rápido (o mantén Ctrl+Alt+F10)"),
            IsCheckable = true,
            IsChecked = _session?.Runner.FastForward == true,
            IsEnabled = _session != null,
        };
        fast.Click += (_, _) => SetFastForward(_session?.Runner.FastForward != true);
        SpeedMenu.Items.Add(fast);
        SpeedMenu.Items.Add(new Separator());
        SpeedMenu.Items.Add(new MenuItem { Header = T("Ctrl+Alt+F2 frena, Ctrl+Alt+F3 acelera, Ctrl+Alt+F1 vuelve al 100 %"), IsEnabled = false });
        SpeedMenu.Items.Add(new MenuItem
        {
            Header = Literal(T($"Velocidad configurada: {_config.Machine.CyclesPerMs:N0} instrucciones por ms (en Configuración)")),
            IsEnabled = false,
        });
    }

    #endregion

    #region Instantáneas rápidas y miniaturas

    string QuickSnapshotPath => Path.Combine(SnapshotDir, EmulatorSession.QuickSnapshotName(_config.ActiveProfile) + Emu.Machine.Snapshots.MachineSnapshot.Extension);

    byte[]? SnapshotThumbnail()
    {
        if (_renderer.Width == 0) return null;
        var thumb = Screenshots.Thumbnail(_renderer.Pixels, _renderer.Width, _renderer.Height, 256, out int height);
        return Screenshots.Png(Screenshots.ToBitmap(thumb, 256, height));
    }

    async Task QuickSave()
    {
        if (_session is null) return;
        try
        {
            await _session.SaveSnapshot(_dataDir, SnapshotThumbnail(), EmulatorSession.QuickSnapshotName(_config.ActiveProfile));
            ShowOsd(T("Instantánea rápida guardada (Ctrl+Alt+F9 para volver a ella)"));
        }
        catch (Exception ex)
        {
            ShowOsd(T($"No se pudo guardar la instantánea: {ex.Message}"));
        }
    }

    void QuickLoad()
    {
        if (!File.Exists(QuickSnapshotPath))
        {
            ShowOsd(T("No hay instantánea rápida de esta versión: guárdala con Ctrl+Alt+F5"));
            return;
        }
        LoadSnapshot(QuickSnapshotPath, confirm: false);
        if (_session != null) ShowOsd(T("Instantánea rápida cargada"));
    }

    void AddQuickSnapshotItems()
    {
        var save = new MenuItem { Header = T("Guardado _rápido"), InputGestureText = "Ctrl+Alt+F5", IsEnabled = _session != null, Icon = Glyph("", "IconGreen") };
        save.Click += async (_, _) => await QuickSave();
        SnapshotsMenu.Items.Add(save);
        bool exists = File.Exists(QuickSnapshotPath);
        var load = new MenuItem { Header = T("Carga rápi_da"), InputGestureText = "Ctrl+Alt+F9", IsEnabled = exists, Icon = Glyph("", "IconCyan") };
        load.Click += (_, _) => QuickLoad();
        if (exists) SetSnapshotPreview(load, QuickSnapshotPath);
        SnapshotsMenu.Items.Add(load);
    }

    /// <summary>Al pasar el ratón por una instantánea del menú se ve su miniatura y su descripción.</summary>
    void SetSnapshotPreview(MenuItem item, string path)
    {
        item.ToolTip = "";
        item.ToolTipOpening += (_, _) =>
        {
            var panel = new StackPanel();
            try
            {
                using var file = File.OpenRead(path);
                if (Emu.Machine.Snapshots.MachineSnapshot.ReadThumbnail(file) is { } png)
                {
                    var image = new BitmapImage();
                    image.BeginInit();
                    image.StreamSource = new MemoryStream(png);
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.EndInit();
                    panel.Children.Add(new Image { Source = image, Width = 256, Height = 192, Margin = new Thickness(0, 0, 0, 6) });
                }
                file.Position = 0;
                var info = Emu.Machine.Snapshots.MachineSnapshot.ReadInfo(file);
                panel.Children.Add(new TextBlock { Text = $"{info.Created:d/M/yyyy HH:mm:ss}\n{info.Description}", MaxWidth = 360, TextWrapping = TextWrapping.Wrap });
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException or NotSupportedException)
            {
                panel.Children.Add(new TextBlock { Text = T("No se pudo leer la instantánea") });
            }
            item.ToolTip = panel;
        };
    }

    #endregion

    #region Puertos

    void PortsMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (!OpenedItself(sender, e)) return;
        PortsMenu.Items.Clear();
        var input = _config.Input;

        // Joystick
        int pads = _gamepad.ConnectedCount;
        string padState = !input.GamePort ? T("sin puerto de juegos")
            : !input.UseGamepad ? T("mandos desactivados")
            : pads == 0 ? T("sin mando conectado") : pads == 1 ? T("1 mando conectado") : T($"{pads} mandos conectados");
        var joystick = new MenuItem { Header = $"_Joystick: {padState}", Icon = Glyph("", "IconGreen") };
        var port = new MenuItem { Header = T("_Puerto de juegos instalado (201h)"), IsCheckable = true, IsChecked = input.GamePort };
        port.Click += (_, _) => ChangeHardware(() => input.GamePort = !input.GamePort);
        joystick.Items.Add(port);
        var usePad = new MenuItem { Header = T("Usar los _mandos de Xbox (XInput)"), IsCheckable = true, IsChecked = input.UseGamepad };
        usePad.Click += (_, _) =>
        {
            input.UseGamepad = !input.UseGamepad;
            ConfigStore.Save(_config, _configPath);
        };
        joystick.Items.Add(usePad);
        var keys = new MenuItem { Header = T("_Asignar teclas a los botones del mando..."), Icon = Glyph("", "IconCyan") };
        keys.Click += (_, _) =>
        {
            var dialog = new PadKeysDialog(input.PadKeys) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            input.PadKeys = dialog.Keys;
            ConfigStore.Save(_config, _configPath);
        };
        joystick.Items.Add(keys);
        joystick.Items.Add(new Separator());
        joystick.Items.Add(new MenuItem
        {
            Header = _gamepad.Unavailable ? T("XInput no está disponible en este Windows")
                : T("Stick izquierdo: joystick A · derecho: joystick B · A, B, X, Y: botones 1-4"),
            IsEnabled = false,
        });
        PortsMenu.Items.Add(joystick);
        PortsMenu.Items.Add(new Separator());

        // Puertos serie
        foreach (var (name, address, config, set) in new (string, string, SerialPortConfig, Action<SerialPortConfig>)[]
                 {
                     ("COM1", "3F8h, IRQ 4", _config.Ports.Com1, c => _config.Ports.Com1 = c),
                     ("COM2", "2F8h, IRQ 3", _config.Ports.Com2, c => _config.Ports.Com2 = c),
                 })
        {
            var item = new MenuItem
            {
                Header = Literal($"{name} ({address}): {config}") + "...",
                Icon = Glyph("", config.Mode == SerialMode.None ? "IconGray" : "IconCyan"),
                ToolTip = SerialLiveState(name == "COM1" ? 0 : 1),
            };
            item.Click += (_, _) =>
            {
                var dialog = new SerialPortDialog(name, config) { Owner = this };
                if (dialog.ShowDialog() == true) ChangeHardware(() => set(dialog.Result));
            };
            PortsMenu.Items.Add(item);
        }
        PortsMenu.Items.Add(new Separator());

        // Puerto paralelo
        var ports = _config.Ports;
        string lptState = ports.Lpt1 switch
        {
            ParallelMode.None => T("no instalado"),
            ParallelMode.Printer => T($"impresora → {T(PrintNames[ports.PrintOutput]).Split(':')[0]}"),
            ParallelMode.Covox => "Covox Speech Thing",
            _ => "Disney Sound Source",
        };
        var lpt = new MenuItem { Header = $"_LPT1 (378h): {lptState}", Icon = Glyph("", ports.Lpt1 == ParallelMode.None ? "IconGray" : "IconYellow") };
        foreach (var (mode, label) in new[]
                 {
                     (ParallelMode.None, T("Sin instalar")),
                     (ParallelMode.Printer, T("Impresora (lo impreso se guarda en un fichero)")),
                     (ParallelMode.Covox, T("Covox Speech Thing (sonido digital de 8 bits)")),
                     (ParallelMode.DisneySoundSource, T("Disney Sound Source (sonido digital a 7 kHz)")),
                 })
            AddChoice(lpt, label, ports.Lpt1 == mode, () => ChangeHardware(() => ports.Lpt1 = mode));
        if (ports.Lpt1 == ParallelMode.Printer)
        {
            lpt.Items.Add(new Separator());
            foreach (var (format, label) in PrintNames)
                AddChoice(lpt, T(label), ports.PrintOutput == format, () => SetPrintOutput(format));
            lpt.Items.Add(new Separator());
            int pending = _session?.Machine.Printer?.Pending ?? 0;
            var flush = new MenuItem { Header = T($"_Terminar la impresión ahora{(pending > 0 ? T($" ({pending:N0} bytes en cola)") : "")}"), IsEnabled = pending > 0 };
            flush.Click += (_, _) => _session?.Runner.Post(m => m.Printer?.Flush());
            lpt.Items.Add(flush);
            var open = new MenuItem { Header = T("_Abrir la carpeta de impresiones"), Icon = Glyph("", "IconYellow") };
            open.Click += (_, _) => OpenFolder(ports.ResolvePrintFolder());
            lpt.Items.Add(open);
            lpt.Items.Add(new MenuItem { Header = T("Cada trabajo se guarda a los 3 segundos de terminar de imprimir"), IsEnabled = false });
        }
        PortsMenu.Items.Add(lpt);
        PortsMenu.Items.Add(new Separator());

        // Red IPX: lo configurado y, con la máquina en marcha, cómo va la conexión
        var network = _config.Network;
        var ipx = new MenuItem
        {
            Header = Literal(T($"Red IPX: {network}")) + "...",
            Icon = Glyph("\uE968", network.Mode == NetworkMode.Off ? "IconGray" : "IconCyan"),
        };
        ipx.Click += (_, _) =>
        {
            var dialog = new NetworkDialog(network) { Owner = this };
            if (dialog.ShowDialog() == true) ChangeHardware(() => _config.Network = dialog.Result);
        };
        PortsMenu.Items.Add(ipx);
        if (_session?.Machine.Ipx is { } link)
            PortsMenu.Items.Add(new MenuItem { Header = Literal(T("Ahora: ") + link.Status), IsEnabled = false, Icon = Glyph("\uE946", link.Error != null ? "IconYellow" : "IconGray") });
        PortsMenu.Items.Add(new Separator());
        PortsMenu.Items.Add(new MenuItem { Header = T("Los cambios de hardware se aplican al reiniciar la máquina"), IsEnabled = false });
    }

    static readonly Dictionary<PrintOutput, string> PrintNames = new()
    {
        [PrintOutput.Pdf] = N("PDF: el texto en páginas A4"),
        [PrintOutput.Text] = N("Texto: un .txt con el texto impreso"),
        [PrintOutput.Raw] = N("Sin convertir: los bytes tal cual (.prn)"),
    };

    void SetPrintOutput(PrintOutput output)
    {
        _config.Ports.PrintOutput = output;
        ConfigStore.Save(_config, _configPath);
        var format = ToPrintFormat(output);
        _session?.Runner.Post(m => { if (m.Printer != null) m.Printer.Format = format; });
    }

    static PrintFormat ToPrintFormat(PrintOutput output) =>
        output switch { PrintOutput.Text => PrintFormat.Text, PrintOutput.Raw => PrintFormat.Raw, _ => PrintFormat.Pdf };

    /// <summary>Estado actual del puerto serie (conexión del módem o del null-modem), para la ayuda del menú.</summary>
    string? SerialLiveState(int index)
    {
        var peer = _session?.Machine.SerialPorts.ElementAtOrDefault(index)?.Peer;
        return peer switch
        {
            Emu.Machine.Serial.HayesModem modem => modem.ListenError ?? (modem.Connected ? T("Módem: llamada en curso") : T("Módem: colgado")),
            Emu.Machine.Serial.NullModemLink link => link.Problem ?? (link.Connected ? T("Null-modem: conectado") : T("Null-modem: esperando al otro extremo")),
            Emu.Machine.Input.SerialMouse => T("Ratón serie: carga MOUSE.COM (o el controlador de Windows) en este puerto"),
            _ => null,
        };
    }

    #endregion
}
