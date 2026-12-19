using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Emu.App.Dialogs;
using Emu.Config;
using Emu.Core;
using Emu.Machine;
using Emu.Machine.Dos;
using Emu.Machine.Video;
using Microsoft.Win32;

namespace Emu.App;

public partial class MainWindow : Window
{
    const int WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_SYSKEYDOWN = 0x104, WM_SYSKEYUP = 0x105,
        VK_F11 = 0x7A, VK_RETURN = 0x0D, VK_C = 0x43, VK_V = 0x56;

    readonly string _configPath = ConfigStore.DefaultPath;
    readonly string _dataDir = Path.GetDirectoryName(ConfigStore.DefaultPath)!;
    readonly ScreenRenderer _renderer = new();
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer _hintTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    readonly KeyboardCapture _keyboard;
    readonly AudioOutput _audio = new();
    readonly MidiOutput _midi = new();
    EmulatorConfig _config = new();
    EmulatorSession? _session;

    /// <summary>
    /// Aviso en la barra de estado si el núcleo se compiló sin optimizar (Debug): la CPU emulada va unas 5 veces
    /// más lenta y los juegos no llegan a la velocidad real ni el sonido sale continuo.
    /// </summary>
    static readonly string DebugBuildNote =
        typeof(Emu.Core.X86.Cpu).Assembly.GetCustomAttributes(typeof(DebuggableAttribute), false)
            .OfType<DebuggableAttribute>().Any(a => a.IsJITOptimizerDisabled)
            ? N(" · compilación Debug (lenta): usa Release")
            : "";

    /// <summary>netcoredbg (el depurador de la extensión de C#) desactiva las optimizaciones del JIT aunque se le pida que no.</summary>
    static string DebuggerNote => Debugger.IsAttached && DebugBuildNote.Length == 0
        ? T(" · depurador conectado (~4 veces más lento): usa «rápido, sin depurador»")
        : "";
    WriteableBitmap? _bitmap;
    double _lastFrameMs;
    int _framesShown;            // fotogramas dibujados desde el último refresco de la barra de estado
    double _renderMs;            // tiempo gastado en dibujarlos
    double _lastStatusMs;

    // Estado de la ventana antes de pasar a pantalla completa
    bool _fullScreen;
    WindowState _savedState;
    WindowStyle _savedStyle;
    ResizeMode _savedResize;

    public MainWindow()
    {
        InitializeComponent();
        _keyboard = new KeyboardCapture(codes => _session?.Machine.Keyboard.EnqueueFromHost(codes));
        _statusTimer.Tick += (_, _) => RefreshStatus();
        _statusTimer.Start();
        _hintTimer.Tick += (_, _) => { FullScreenHint.Visibility = Visibility.Collapsed; _hintTimer.Stop(); };
        CompositionTarget.Rendering += OnRendering;
        Deactivated += (_, _) =>
        {
            _keyboard.ReleaseAll();
            _session?.Machine.HostMouse.ReleaseAll();
            _gamepad.ReleaseKeys(_session?.Machine);
            SetFastForward(false);
            // Los diálogos propios (avisos en pantalla completa) no devuelven el escritorio a su resolución
            if (OwnedWindows.Count == 0) SuspendResolution();
        };
        Activated += (_, _) => ResumeResolution();
        Closed += (_, _) =>
        {
            RestoreResolution();
            ComponentDispatcher.ThreadPreprocessMessage -= PreprocessMessage;
            StopSession();
            _audio.Dispose();
            _midi.Dispose();
        };
        // El teclado se captura ANTES de que WPF lo procese: si no, Tab, las flechas o Alt moverían el foco
        // por los menús y la barra de herramientas en vez de llegar a DOS.
        ComponentDispatcher.ThreadPreprocessMessage += PreprocessMessage;

        LoadConfig();
        StartSession();
    }

    IntPtr _hwnd;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
    }

    void PreprocessMessage(ref MSG msg, ref bool handled)
    {
        // Solo los mensajes de esta ventana (no los de los diálogos) y con la ventana activa
        if (handled || msg.hwnd != _hwnd || !IsActive) return;

        // F11 y Alt+Intro (como en DOSBox) quedan reservadas para la pantalla completa (no llegan a DOS)
        if (msg.message is WM_KEYDOWN or WM_SYSKEYDOWN && (int)msg.wParam == VK_F11
            || msg.message == WM_SYSKEYDOWN && (int)msg.wParam == VK_RETURN)
        {
            if ((msg.lParam.ToInt64() & 0x40000000) == 0) ToggleFullScreen(); // ignora la repetición automática
            handled = true;
            return;
        }
        if (msg.message == WM_SYSKEYUP && (int)msg.wParam == VK_RETURN)
        {
            handled = true;
            return;
        }
        // Atajos del emulador con Ctrl+Alt+F1-F10 (capturas, grabación, velocidad, instantáneas rápidas)
        if (msg.message is WM_KEYDOWN or WM_SYSKEYDOWN or WM_KEYUP or WM_SYSKEYUP && HandleHotkey(msg.message is WM_KEYDOWN or WM_SYSKEYDOWN, (int)msg.wParam, msg.lParam))
        {
            handled = true;
            return;
        }
        // Ctrl+Mayús+C y Ctrl+Mayús+V: copiar y pegar (tampoco llegan a DOS, ni al pulsarlas ni al soltarlas)
        if (msg.message is WM_KEYDOWN or WM_KEYUP && (int)msg.wParam is VK_C or VK_V
            && System.Windows.Input.Keyboard.Modifiers == (System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Shift))
        {
            if (msg.message == WM_KEYDOWN && (msg.lParam.ToInt64() & 0x40000000) == 0)
            {
                if ((int)msg.wParam == VK_C) CopyScreen();
                else PasteClipboard();
            }
            handled = true;
            return;
        }
        // Con un menú abierto, el teclado es del menú
        if (_session != null && !IsMenuOpen() && _keyboard.Process(msg.hwnd, msg.message, msg.wParam, msg.lParam))
            handled = true;
    }

    bool IsMenuOpen() => MainMenu.Items.OfType<MenuItem>().Any(m => m.IsSubmenuOpen);

    /// <summary>Icono de menú: glifo de la fuente de iconos con el color indicado (recurso IconXxx).</summary>
    TextBlock Glyph(string glyph, string brushKey) => new()
    {
        Text = glyph,
        Style = (Style)FindResource("Glyph"),
        Foreground = (Brush)FindResource(brushKey),
    };

    #region Sesión

    void LoadConfig()
    {
        string defaults = Path.Combine(AppContext.BaseDirectory, "config.default.json");
        try
        {
            _config = ConfigStore.LoadOrCreate(_configPath, defaults);
        }
        catch (Exception ex)
        {
            MessageDialog.Show(this, T($"No se pudo leer {_configPath}:\n{ex.Message}"), T("Configuración"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            _config = new EmulatorConfig();
        }
        ApplyLanguage();
        _midi.Open(_config.Sound.MidiDevice);
        LoadSoundFont();
        ApplyFilter();
    }

    /// <summary>
    /// Pone el idioma de la configuración. Los textos del XAML cambian solos y casi todos los menús se rellenan al
    /// abrirse: aquí se rehace lo que se escribe desde el código una sola vez.
    /// </summary>
    void ApplyLanguage()
    {
        LanguageSource.Instance.Language = _config.Language;
        WelcomeTitle.Text = T($"Bienvenido a {AppInfo.Name}");
        DosDownloadMenu.Items.Clear();
        foreach (var item in DosDownloadItems()) DosDownloadMenu.Items.Add(item);
        RefreshVersionMenu();
        ApplySound();
        UpdateRecordStatus();
        RefreshStatus();
    }

    void ApplySound()
    {
        _audio.Volume = Math.Clamp(_config.Machine.Volume, 0, 100) / 100f;
        _audio.Muted = _config.Machine.Muted;
        _midi.Volume = _audio.Volume;
        _midi.Muted = _config.Machine.Muted;
        MuteText.Text = _config.Machine.Muted ? T("Silencio") : T("Sonido");
        MuteGlyph.Text = _config.Machine.Muted ? "" : "";
        MuteGlyph.Foreground = (Brush)FindResource(_config.Machine.Muted ? "IconRed" : "IconCyan");
    }

    void StartSession(Func<EmulatorSession>? create = null)
    {
        StopSession();
        ScreenMessage.Text = "";
        WelcomePanel.Visibility = _config.Profiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_config.Profiles.Count == 0)
        {
            RefreshStatus();
            return;
        }
        try
        {
            _session = create?.Invoke() ?? EmulatorSession.Start(_config, _dataDir);
            if (_session.InstallationFinished && _config.Active is { } installed)
            {
                // La instalación terminó (C: ya arranca): a partir de ahora el perfil arranca desde el disco duro
                installed.BootFromFloppy = false;
                ConfigStore.Save(_config, _configPath);
            }
            _session.Runner.Faulted += ex => Dispatcher.BeginInvoke(() =>
                ScreenMessage.Text = T($"La emulación se ha detenido por un error:\n{ex.GetType().Name}: {ex.Message}"));
            _audio.Source = _session.Machine.Mixer.Output;
            ConnectMidi();
            AttachSession();
        }
        catch (Exception ex)
        {
            _session = null;
            ScreenMessage.Text = T($"No se pudo encender la máquina:\n{ex.Message}");
        }
        _paused = false;
        RefreshStatus();
    }

    void StopSession()
    {
        DetachSession();
        _audio.Source = null;
        if (_session != null) _session.Machine.Mpu401.Output = null;
        _midi.Reset();
        _session?.Dispose();
        _session = null;
        RefreshStatus();
    }

    #endregion

    #region Pantalla

    void OnRendering(object? sender, EventArgs e)
    {
        double now = _clock.Elapsed.TotalMilliseconds;
        // Rendering llega con cada refresco del monitor (~16,6 ms a 60 Hz, con algo de variación): se deja margen para
        // no descartar uno de cada dos y quedarse en 30 fps; en monitores más rápidos se limita a unos 75 fps.
        if (now - _lastFrameMs < 13) return;
        _lastFrameMs = now;
        if (_session is null) return;

        // Cursor: 8 fotogramas encendido / 8 apagado a 70 Hz; parpadeo de caracteres al doble de periodo.
        bool cursorOn = (long)(now / 114) % 2 == 0;
        bool blinkOn = (long)(now / 228) % 2 == 0;
        _renderer.TextBackground = DisplayConfig.ParseColor(_config.Display.TextBackground);
        _renderer.TextForeground = DisplayConfig.ParseColor(_config.Display.TextForeground);
        _renderer.Render(_session.Machine, blinkOn, cursorOn);
        _framesShown++;

        PresentFrame();
        AfterFrame();

        if (_renderer.Message != null) ScreenMessage.Text = _renderer.Message;

        // El cursor de Windows se oculta sobre la pantalla cuando DOS dibuja el suyo, o en modo gráfico con el ratón
        // inicializado (muchos juegos ocultan el de INT 33h y pintan su propio puntero)
        var mouse = _session.Machine.Mouse;
        bool graphics = _session.Machine.IsGraphicsMode;
        // Con un controlador PS/2 del BIOS (Windows 3.x) el puntero lo dibuja el propio programa
        bool hide = mouse.Visible || (mouse.Installed && graphics) || _session.Machine.Bios.Ps2MouseActive;
        var cursor = hide ? System.Windows.Input.Cursors.None : null;
        if (ScreenGrid.Cursor != cursor) ScreenGrid.Cursor = cursor;
        _renderMs += _clock.Elapsed.TotalMilliseconds - now;
    }

    #endregion

    #region Ratón

    void ReportMouse(System.Windows.Input.MouseEventArgs e)
    {
        if (_session is null) return;
        var p = e.GetPosition(ScreenGrid);
        _session.Machine.HostMouse.MoveTo(p.X / ScreenGrid.ActualWidth, p.Y / ScreenGrid.ActualHeight);
    }

    void Screen_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_selection is not null)
        {
            UpdateSelection(e);
            return;
        }
        ReportMouse(e);
    }

    void Screen_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_session is null || ButtonOf(e) is not int button) return;
        // Ctrl+Mayús y arrastrar: selección de texto para copiar (el ratón de DOS no se entera)
        if (e.ChangedButton == System.Windows.Input.MouseButton.Left
            && System.Windows.Input.Keyboard.Modifiers == (System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Shift)
            && CellAt(e) is { } cell)
        {
            _selection = (cell, cell);
            ShowSelection();
            ScreenGrid.CaptureMouse();
            e.Handled = true;
            return;
        }
        ReportMouse(e);
        _session.Machine.HostMouse.SetButton(button, true);
        ScreenGrid.CaptureMouse(); // la liberación llega aunque el puntero salga de la pantalla
        e.Handled = true;
    }

    void Screen_MouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_session is null || ButtonOf(e) is not int button) return;
        if (_selection is { } selection && e.ChangedButton == System.Windows.Input.MouseButton.Left)
        {
            UpdateSelection(e);
            selection = _selection.Value;
            _selection = null;
            SelectionBox.Visibility = Visibility.Collapsed;
            ScreenGrid.ReleaseMouseCapture();
            var (a, b) = selection;
            string text = TextClipboard.GetText(_session.Machine,
                Math.Min(a.Col, b.Col), Math.Min(a.Row, b.Row), Math.Max(a.Col, b.Col), Math.Max(a.Row, b.Row));
            if (text.Length > 0) SetClipboardText(text);
            e.Handled = true;
            return;
        }
        ReportMouse(e);
        _session.Machine.HostMouse.SetButton(button, false);
        if (System.Windows.Input.Mouse.LeftButton == System.Windows.Input.MouseButtonState.Released
            && System.Windows.Input.Mouse.RightButton == System.Windows.Input.MouseButtonState.Released
            && System.Windows.Input.Mouse.MiddleButton == System.Windows.Input.MouseButtonState.Released)
            ScreenGrid.ReleaseMouseCapture();
        e.Handled = true;
    }

    static int? ButtonOf(System.Windows.Input.MouseButtonEventArgs e) => e.ChangedButton switch
    {
        System.Windows.Input.MouseButton.Left => Emu.Machine.Input.HostMouse.Left,
        System.Windows.Input.MouseButton.Right => Emu.Machine.Input.HostMouse.Right,
        System.Windows.Input.MouseButton.Middle => Emu.Machine.Input.HostMouse.Middle,
        _ => null,
    };

    #endregion

    #region Copiar y pegar

    ((int Col, int Row) Start, (int Col, int Row) End)? _selection;

    /// <summary>Celda de texto bajo el puntero (null en modo gráfico).</summary>
    (int Col, int Row)? CellAt(System.Windows.Input.MouseEventArgs e)
    {
        if (_session is null || TextClipboard.TextSize(_session.Machine) is not var (cols, rows)) return null;
        var p = e.GetPosition(ScreenGrid);
        int col = Math.Clamp((int)(p.X / ScreenGrid.ActualWidth * cols), 0, cols - 1);
        int row = Math.Clamp((int)(p.Y / ScreenGrid.ActualHeight * rows), 0, rows - 1);
        return (col, row);
    }

    void UpdateSelection(System.Windows.Input.MouseEventArgs e)
    {
        if (_selection is not { } s || CellAt(e) is not { } cell) return;
        _selection = (s.Start, cell);
        ShowSelection();
    }

    void ShowSelection()
    {
        if (_selection is not var ((c0, r0), (c1, r1)) || _session is null || TextClipboard.TextSize(_session.Machine) is not var (cols, rows))
            return;
        double cellW = ScreenGrid.ActualWidth / cols, cellH = ScreenGrid.ActualHeight / rows;
        System.Windows.Controls.Canvas.SetLeft(SelectionBox, Math.Min(c0, c1) * cellW);
        System.Windows.Controls.Canvas.SetTop(SelectionBox, Math.Min(r0, r1) * cellH);
        SelectionBox.Width = (Math.Abs(c1 - c0) + 1) * cellW;
        SelectionBox.Height = (Math.Abs(r1 - r0) + 1) * cellH;
        SelectionBox.Visibility = Visibility.Visible;
    }

    void EditMenu_Opened(object sender, RoutedEventArgs e)
    {
        bool text = _session != null && TextClipboard.TextSize(_session.Machine) != null;
        CopyItem.Header = text || _session is null ? T("_Copiar la pantalla (texto)") : T("_Copiar la pantalla (imagen)");
        CopyItem.IsEnabled = _session != null;
        PasteItem.IsEnabled = _session != null && Clipboard.ContainsText();
        StopPasteItem.IsEnabled = _session != null && _session.Machine.Bios.IsTyping;
    }

    void Copy_Click(object sender, RoutedEventArgs e) => CopyScreen();

    void Paste_Click(object sender, RoutedEventArgs e) => PasteClipboard();

    void StopPaste_Click(object sender, RoutedEventArgs e) => _session?.Runner.Post(m => m.Bios.CancelTyping());

    /// <summary>En modo texto copia el texto de la pantalla; en modo gráfico, la imagen.</summary>
    void CopyScreen()
    {
        if (_session is null) return;
        if (TextClipboard.TextSize(_session.Machine) != null)
            SetClipboardText(TextClipboard.GetText(_session.Machine));
        else if (_bitmap != null)
            RetryClipboard(() => Clipboard.SetImage(_bitmap));
    }

    void PasteClipboard()
    {
        if (_session is null) return;
        string? text = null;
        RetryClipboard(() => text = Clipboard.ContainsText() ? Clipboard.GetText() : null);
        if (string.IsNullOrEmpty(text)) return;
        _session.Runner.Post(m => m.Bios.PasteText(text));
    }

    static void SetClipboardText(string text) => RetryClipboard(() => Clipboard.SetText(text));

    /// <summary>El portapapeles puede estar abierto por otro programa un instante: se reintenta un par de veces.</summary>
    static void RetryClipboard(Action action)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (System.Runtime.InteropServices.COMException) when (attempt < 3)
            {
                Thread.Sleep(50);
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                return;
            }
        }
    }

    #endregion

    #region Sonido

    /// <summary>
    /// SubmenuOpened sube por el árbol: abrir un submenú hijo lo dispara también en el padre. Si el padre se
    /// reconstruyera entonces, el hijo se cerraría al instante y sus opciones no se podrían pulsar.
    /// </summary>
    static bool OpenedItself(object sender, RoutedEventArgs e) => ReferenceEquals(e.OriginalSource, sender);

    void SoundMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (!OpenedItself(sender, e)) return;
        SoundMenu.Items.Clear();
        if (_audio.Error is { } error)
        {
            SoundMenu.Items.Add(new MenuItem { Header = error, IsEnabled = false, Icon = Glyph("", "IconYellow") });
            SoundMenu.Items.Add(new Separator());
        }
        var mute = new MenuItem { Header = T("_Silenciar"), IsCheckable = true, IsChecked = _config.Machine.Muted, Icon = Glyph("", "IconRed") };
        mute.Click += MuteToggle_Click;
        SoundMenu.Items.Add(mute);
        SoundMenu.Items.Add(RecordAudioItem());
        SoundMenu.Items.Add(new Separator());
        foreach (int level in new[] { 25, 50, 80, 100 })
        {
            var item = new MenuItem { Header = T($"Volumen {level} %"), IsCheckable = true, IsChecked = _config.Machine.Volume == level, Icon = Glyph("", "IconCyan") };
            item.Click += (_, _) =>
            {
                _config.Machine.Volume = level;
                _config.Machine.Muted = false;
                ConfigStore.Save(_config, _configPath);
                ApplySound();
            };
            SoundMenu.Items.Add(item);
        }
        SoundMenu.Items.Add(new Separator());

        var sound = _config.Sound;
        var blaster = new MenuItem
        {
            Header = "Sound _Blaster: " + (sound.SoundBlaster
                ? $"{T(BlasterNames[sound.BlasterModel]).Split(':')[0]} · {Literal(Blaster(sound))}"
                : T("no instalada")),
            Icon = Glyph("", "IconYellow"),
        };
        var blasterOn = new MenuItem { Header = T("_Instalada"), IsCheckable = true, IsChecked = sound.SoundBlaster };
        blasterOn.Click += (_, _) => ChangeHardware(() => sound.SoundBlaster = !sound.SoundBlaster);
        blaster.Items.Add(blasterOn);
        blaster.Items.Add(new Separator());
        foreach (var (model, name) in BlasterNames)
            AddChoice(blaster, T(name), sound.BlasterModel == model, () => ChangeHardware(() => sound.BlasterModel = model), sound.SoundBlaster);
        blaster.Items.Add(new Separator());
        var port =new MenuItem { Header = T($"_Puerto: {sound.BlasterPort:X}h"), IsEnabled = sound.SoundBlaster };
        foreach (int p in SoundConfig.BlasterPorts)
            AddChoice(port, $"{p:X}h", p == sound.BlasterPort, () => ChangeHardware(() => sound.BlasterPort = p));
        var irq = new MenuItem { Header = $"_IRQ: {sound.BlasterIrq}", IsEnabled = sound.SoundBlaster };
        foreach (int i in SoundConfig.BlasterIrqs)
            AddChoice(irq, i == 2 ? T("2 (en un AT llega como IRQ 9)") : $"{i}", i == sound.BlasterIrq, () => ChangeHardware(() => sound.BlasterIrq = i));
        var dma = new MenuItem { Header = $"_DMA: {sound.BlasterDma}", IsEnabled = sound.SoundBlaster };
        foreach (int d in SoundConfig.BlasterDmas)
            AddChoice(dma, $"{d}", d == sound.BlasterDma, () => ChangeHardware(() => sound.BlasterDma = d));
        var highDma = new MenuItem
        {
            Header = T($"DMA de _16 bits: {sound.BlasterHighDma}"),
            IsEnabled = sound.SoundBlaster && sound.BlasterModel == SoundBlasterModel.Sb16,
        };
        foreach (int d in SoundConfig.BlasterHighDmas)
            AddChoice(highDma, $"{d}", d == sound.BlasterHighDma, () => ChangeHardware(() => sound.BlasterHighDma = d));
        blaster.Items.Add(port);
        blaster.Items.Add(irq);
        blaster.Items.Add(dma);
        blaster.Items.Add(highDma);
        SoundMenu.Items.Add(blaster);

        var gus = new MenuItem
        {
            Header = "_Gravis Ultrasound: " + (sound.Gus
                ? Literal(Emu.Machine.Dos.AutoexecPatcher.UltrasndLine(sound.GusPort, sound.GusIrq, sound.GusDma)[4..])
                : T("no instalada")),
            Icon = Glyph("", "IconGreen"),
        };
        var gusOn = new MenuItem { Header = T("_Instalada (1 MB, 32 voces)"), IsCheckable = true, IsChecked = sound.Gus };
        gusOn.Click += (_, _) => ChangeHardware(() => sound.Gus = !sound.Gus);
        gus.Items.Add(gusOn);
        gus.Items.Add(new Separator());
        var gusPort = new MenuItem { Header = T($"_Puerto: {sound.GusPort:X}h"), IsEnabled = sound.Gus };
        foreach (int p in SoundConfig.GusPorts)
            AddChoice(gusPort, $"{p:X}h", p == sound.GusPort, () => ChangeHardware(() => sound.GusPort = p));
        var gusIrq = new MenuItem { Header = $"_IRQ: {sound.GusIrq}", IsEnabled = sound.Gus };
        foreach (int i in SoundConfig.GusIrqs)
            AddChoice(gusIrq, i == 2 ? T("2 (en un AT llega como IRQ 9)") : $"{i}", i == sound.GusIrq, () => ChangeHardware(() => sound.GusIrq = i));
        var gusDma = new MenuItem { Header = $"_DMA: {sound.GusDma}", IsEnabled = sound.Gus };
        foreach (int d in SoundConfig.GusDmas)
            AddChoice(gusDma, $"{d}", d == sound.GusDma, () => ChangeHardware(() => sound.GusDma = d));
        gus.Items.Add(gusPort);
        gus.Items.Add(gusIrq);
        gus.Items.Add(gusDma);
        SoundMenu.Items.Add(gus);

        bool opl3 = sound.SoundBlaster && sound.BlasterModel != SoundBlasterModel.Sb2;
        var adlib = new MenuItem { Header = opl3 ? T("_AdLib (música FM OPL3 en 388h)") : T("_AdLib (música FM OPL2 en 388h)"), IsCheckable = true, IsChecked = sound.Adlib, Icon = Glyph("", "IconGreen") };
        adlib.Click += (_, _) => ChangeHardware(() => sound.Adlib = !sound.Adlib);
        SoundMenu.Items.Add(adlib);

        // MIDI: la interfaz MPU-401 y el sintetizador de Windows por el que suena
        string device = sound.UseSoundFont && _soundFont != null ? Path.GetFileName(sound.SoundFont!) : sound.MidiDevice ?? T("sintetizador de Windows");
        var midi = new MenuItem
        {
            Header = "_MIDI: " + (sound.Mpu401 ? $"MPU-401 → {Literal(device)}" : T("sin MPU-401")),
            Icon = Glyph("", "IconCyan"),
        };
        var mpu = new MenuItem { Header = T("_MPU-401 instalada (330h, modo UART)"), IsCheckable = true, IsChecked = sound.Mpu401 };
        mpu.Click += (_, _) => ChangeHardware(() => sound.Mpu401 = !sound.Mpu401);
        midi.Items.Add(mpu);
        midi.Items.Add(new Separator());
        midi.Items.Add(new MenuItem { Header = T("Salida (se cambia al momento):"), IsEnabled = false });
        if (sound.SoundFont is { } font)
            AddChoice(midi, $"SoundFont: {Literal(Path.GetFileName(font))}", sound.UseSoundFont, () => SetSoundFont(font));
        var chooseFont = new MenuItem { Header = T("_Elegir una SoundFont (.sf2)..."), Icon = Glyph("\uE8E5", "IconGreen") };
        chooseFont.Click += (_, _) => ChooseSoundFont();
        midi.Items.Add(chooseFont);
        midi.Items.Add(new Separator());
        AddChoice(midi, T("Sintetizador de Windows (asignador MIDI)"), !sound.UseSoundFont && sound.MidiDevice is null, () => SetMidiDevice(null));
        foreach (string name in MidiOutput.Devices())
            AddChoice(midi, name, !sound.UseSoundFont && sound.MidiDevice == name, () => SetMidiDevice(name));
        SoundMenu.Items.Add(midi);
        if (_soundFontError is { } fontError)
            SoundMenu.Items.Add(new MenuItem { Header = Literal(fontError), IsEnabled = false, Icon = Glyph("\uE7BA", "IconYellow") });
        if (_midi.Error is { } midiError)
            SoundMenu.Items.Add(new MenuItem { Header = Literal(midiError), IsEnabled = false, Icon = Glyph("", "IconYellow") });

        if (_session != null)
        {
            SoundMenu.Items.Add(new Separator());
            SoundMenu.Items.Add(new MenuItem { Header = Literal(T("Ahora: ") + DescribeSound(_session.Machine.Options)), IsEnabled = false });
        }
    }

    static readonly Dictionary<SoundBlasterModel, string> BlasterNames = new()
    {
        [SoundBlasterModel.Sb16] = N("16: 16 bits estéreo, OPL3 (la de DOSBox)"),
        [SoundBlasterModel.SbPro2] = N("Pro 2: 8 bits estéreo, OPL3"),
        [SoundBlasterModel.Sb2] = N("2.0: 8 bits mono, OPL2"),
    };

    static string Blaster(SoundConfig s) => Emu.Hardware.Audio.SoundBlaster.BlasterVariable(
        s.BlasterPort, s.BlasterIrq, s.BlasterDma, s.BlasterModel, s.BlasterHighDma, s.Mpu401);

    static string DescribeSound(MachineOptions o)
    {
        var parts = new List<string>();
        if (o.SoundBlaster)
            parts.Add($"Sound Blaster {T(BlasterNames[o.BlasterModel]).Split(':')[0]} ({Emu.Hardware.Audio.SoundBlaster.BlasterVariable(o.BlasterPort, o.BlasterIrq, o.BlasterDma, o.BlasterModel, o.BlasterHighDma, o.Mpu401)})");
        if (o.Adlib) parts.Add(o.SoundBlaster && o.BlasterModel != SoundBlasterModel.Sb2 ? "AdLib (OPL3)" : "AdLib");
        if (o.Gus) parts.Add($"Gravis Ultrasound ({o.GusPort:X}h, IRQ {o.GusIrq}, DMA {o.GusDma})");
        if (o.Mpu401) parts.Add("MPU-401");
        parts.Add(T("altavoz"));
        return string.Join(" · ", parts);
    }

    void SetMidiDevice(string? name)
    {
        _config.Sound.MidiDevice = name;
        _config.Sound.UseSoundFont = false;
        ConfigStore.Save(_config, _configPath);
        _midi.Open(name);
        LoadSoundFont();
        ConnectMidi();
    }

    void MuteToggle_Click(object sender, RoutedEventArgs e)
    {
        _config.Machine.Muted = !_config.Machine.Muted;
        ConfigStore.Save(_config, _configPath);
        ApplySound();
    }

    #endregion

    #region Pantalla completa

    void ToggleFullScreen()
    {
        _fullScreen = !_fullScreen;
        var chrome = _fullScreen ? Visibility.Collapsed : Visibility.Visible;
        MainMenu.Visibility = MainToolBar.Visibility = MainStatusBar.Visibility = chrome;

        if (_fullScreen)
        {
            _savedState = WindowState;
            _savedStyle = WindowStyle;
            _savedResize = ResizeMode;
            WindowState = WindowState.Normal; // necesario para que Maximized cubra la barra de tareas
            ApplyFullScreenResolution();      // antes de maximizar: así la ventana ocupa el monitor con su nueva resolución
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            ScreenPanel.Background = Brushes.Black;
            ShowFullScreenHint();
        }
        else
        {
            RestoreResolution();
            _resolutionSuspended = false;
            WindowStyle = _savedStyle;
            ResizeMode = _savedResize;
            WindowState = _savedState;
            ScreenPanel.Background = (Brush)new BrushConverter().ConvertFrom("#141418")!;
            _hintTimer.Stop();
            FullScreenHint.Visibility = Visibility.Collapsed;
        }
        ApplyScreenFit();
    }

    /// <summary>
    /// En pantalla completa la imagen ocupa el monitor sin margen ni marco: estirada hasta los bordes o con su
    /// proporción 4:3 (bandas negras a los lados en un monitor panorámico). En ventana, siempre 4:3 con marco.
    /// </summary>
    void ApplyScreenFit()
    {
        bool stretch = _fullScreen && _config.Display.FullScreenStretch;
        ScreenViewbox.Stretch = stretch ? Stretch.Fill : Stretch.Uniform;
        ScreenViewbox.Margin = new Thickness(_fullScreen ? 0 : 12);
        ScreenFrame.BorderThickness = new Thickness(_fullScreen ? 0 : 2);
        ScreenFrame.CornerRadius = new CornerRadius(_fullScreen ? 0 : 4);
    }

    void ShowFullScreenHint()
    {
        FullScreenHint.Visibility = Visibility.Visible;
        _hintTimer.Stop();
        _hintTimer.Start();
    }

    /// <summary>En pantalla completa, llevar el ratón al borde de arriba vuelve a mostrar la barra con «Salir».</summary>
    void ScreenPanel_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_fullScreen && e.GetPosition(ScreenPanel).Y < 8 && FullScreenHint.Visibility != Visibility.Visible)
            ShowFullScreenHint();
    }

    // Mientras el ratón está encima, la barra no se esconde
    void FullScreenHint_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e) => _hintTimer.Stop();

    void FullScreenHint_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_fullScreen) _hintTimer.Start();
    }

    void SetFullScreenStretch(bool stretch)
    {
        _config.Display.FullScreenStretch = stretch;
        ConfigStore.Save(_config, _configPath);
        ApplyScreenFit();
    }

    string? _resolutionDevice;   // monitor al que se le ha cambiado la resolución (null: ninguno)
    bool _resolutionSuspended;   // en pantalla completa, pero con la del escritorio porque la ventana no está activa

    /// <summary>Pone en el monitor de la ventana la resolución elegida para la pantalla completa.</summary>
    void ApplyFullScreenResolution()
    {
        if (DisplayConfig.ParseResolution(_config.Display.FullScreenResolution) is not { } wanted) return;
        string? device = DisplayModes.MonitorOf(_hwnd);
        if (DisplayModes.Current(device) == wanted) return;
        if (DisplayModes.Apply(device, wanted.Width, wanted.Height) is { } error)
        {
            MessageDialog.Show(this, error + T("\nSe usa la resolución del escritorio."), T("Pantalla completa"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _resolutionDevice = device;
    }

    void RestoreResolution()
    {
        if (_resolutionDevice is null) return;
        DisplayModes.Restore(_resolutionDevice);
        _resolutionDevice = null;
    }

    /// <summary>Al cambiar a otra ventana (Alt+Tab) el escritorio recupera su resolución, como en los juegos.</summary>
    void SuspendResolution()
    {
        if (_resolutionDevice is null) return;
        RestoreResolution();
        _resolutionSuspended = true;
    }

    void ResumeResolution()
    {
        if (!_fullScreen || !_resolutionSuspended) return;
        _resolutionSuspended = false;
        WindowState = WindowState.Normal;
        ApplyFullScreenResolution();
        WindowState = WindowState.Maximized;
    }

    void DisplayMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (!OpenedItself(sender, e)) return;
        DisplayMenu.Items.Clear();
        var full = new MenuItem { Header = T("Pantalla _completa"), InputGestureText = "F11", Icon = Glyph("", "IconGreen") };
        full.Click += FullScreen_Click;
        DisplayMenu.Items.Add(full);

        // Resolución del monitor en pantalla completa
        string? device = DisplayModes.MonitorOf(_hwnd);
        var desktop = DisplayModes.Current(device);
        var chosen = DisplayConfig.ParseResolution(_config.Display.FullScreenResolution);
        var resolution = new MenuItem
        {
            Header = T("_Resolución en pantalla completa: ") + (chosen is { } c ? $"{c.Width} × {c.Height}" : T("la del escritorio")),
            Icon = Glyph("", "IconCyan"),
        };
        AddChoice(resolution, desktop is { } d ? T($"La del escritorio ({d.Width} × {d.Height})") : T("La del escritorio"), chosen is null,
            () => SetFullScreenResolution(null));
        resolution.Items.Add(new Separator());
        var available = DisplayModes.Available(device);
        foreach (var (w, h) in available)
            AddChoice(resolution, $"{w} × {h}{AspectName(w, h)}", chosen == (w, h), () => SetFullScreenResolution($"{w}x{h}"));
        if (chosen is { } missing && !available.Contains(missing))
            AddChoice(resolution, T($"{missing.Width} × {missing.Height} (este monitor no la tiene)"), true, () => { }, enabled: false);
        DisplayMenu.Items.Add(resolution);

        var fit = new MenuItem
        {
            Header = T("_Imagen en pantalla completa: ") + (_config.Display.FullScreenStretch ? T("toda la pantalla") : T("proporción 4:3")),
            Icon = Glyph("", "IconCyan"),
        };
        AddChoice(fit, T("Estirada a toda la pantalla"), _config.Display.FullScreenStretch, () => SetFullScreenStretch(true));
        AddChoice(fit, T("Con su proporción 4:3 (bandas negras en monitores panorámicos)"), !_config.Display.FullScreenStretch,
            () => SetFullScreenStretch(false));
        DisplayMenu.Items.Add(fit);

        // Colores de la pantalla de texto
        DisplayMenu.Items.Add(new Separator());
        string? bg = _config.Display.TextBackground, fg = _config.Display.TextForeground;
        var scheme = TextSchemes.FirstOrDefault(s => SameColor(s.Background, bg) && SameColor(s.Foreground, fg));
        var colors = new MenuItem
        {
            Header = T("C_olores del texto: ") + T(scheme.Name ?? N("personalizados")),
            Icon = Swatch(bg ?? "#000000", fg ?? "#AAAAAA"),
        };
        foreach (var s in TextSchemes)
        {
            var item = new MenuItem
            {
                Header = Literal(T(s.Name)), IsCheckable = true, IsChecked = s.Name == scheme.Name,
                Icon = Swatch(s.Background ?? "#000000", s.Foreground ?? "#AAAAAA"),
            };
            item.Click += (_, _) => SetTextColors(s.Background, s.Foreground);
            colors.Items.Add(item);
        }
        colors.Items.Add(new Separator());
        colors.Items.Add(ColorChoices(T("Color de _fondo"), BackgroundColors, bg, "#000000", c => SetTextColors(c, _config.Display.TextForeground)));
        colors.Items.Add(ColorChoices(T("Color del _texto"), ForegroundColors, fg, "#AAAAAA", c => SetTextColors(_config.Display.TextBackground, c)));
        colors.Items.Add(new Separator());
        colors.Items.Add(new MenuItem
        {
            Header = T("Cambia el negro y el gris del texto normal de DOS; los programas en color y los gráficos no cambian"),
            IsEnabled = false,
        });
        DisplayMenu.Items.Add(colors);

        // Tarjeta de vídeo que ve el software
        DisplayMenu.Items.Add(new Separator());
        var adapter = new MenuItem { Header = T($"_Tarjeta de vídeo: {T(AdapterNames[_config.Display.Adapter]).Split(':')[0]}"), Icon = Glyph("", "IconYellow") };
        foreach (var (kind, name) in AdapterNames)
            AddChoice(adapter, T(name), _config.Display.Adapter == kind, () => ChangeHardware(() => _config.Display.Adapter = kind));
        DisplayMenu.Items.Add(adapter);
        AddDisplayExtras();
    }

    static readonly Dictionary<VideoAdapter, string> AdapterNames = new()
    {
        [VideoAdapter.Svga] = N("SVGA: VGA con BIOS VESA (256 colores hasta 1024 × 768)"),
        [VideoAdapter.S3Trio64] = N("S3 Trio64: VESA 2.0, color de 16 y 32 bits, acelerador 2D (para Windows 3.x)"),
        [VideoAdapter.Vga] = N("VGA: 320 × 200 en 256 colores y 640 × 480 en 16"),
        [VideoAdapter.Ega] = N("EGA: 640 × 350 en 16 colores, texto de 8 × 14"),
        [VideoAdapter.Cga] = N("CGA: 320 × 200 en 4 colores, texto de 8 × 8"),
        [VideoAdapter.Tandy] = N("Tandy 1000: 320 × 200 en 16 colores y sonido de 3 voces (también PCjr)"),
        [VideoAdapter.Hercules] = N("Hercules: monocroma, texto y gráficos de 720 × 348"),
    };

    /// <summary>Combinaciones de fondo y texto (null = el color original de DOS).</summary>
    static readonly (string Name, string? Background, string? Foreground)[] TextSchemes =
    [
        (N("Original: gris sobre negro"), null, null),
        (N("Blanco sobre negro"), null, "#FFFFFF"),
        (N("Fósforo verde"), "#001400", "#33FF66"),
        (N("Fósforo ámbar"), "#140A00", "#FFB000"),
        (N("Fósforo blanco"), "#101418", "#E8F0FF"),
        (N("Blanco sobre azul"), "#0000AA", "#FFFFFF"),
        (N("Amarillo sobre azul"), "#0000AA", "#FFFF55"),
        (N("Papel: negro sobre blanco"), "#F0F0E8", "#000000"),
    ];

    static readonly (string Name, string? Color)[] BackgroundColors =
    [
        (N("Negro (original)"), null), (N("Gris muy oscuro"), "#202020"), (N("Azul marino"), "#000040"), (N("Azul"), "#0000AA"),
        (N("Verde muy oscuro"), "#001400"), (N("Marrón muy oscuro"), "#140A00"), (N("Granate"), "#400000"), (N("Morado"), "#300040"),
        (N("Gris claro"), "#C0C0C0"), (N("Blanco"), "#F0F0E8"),
    ];

    static readonly (string Name, string? Color)[] ForegroundColors =
    [
        (N("Gris claro (original)"), null), (N("Blanco"), "#FFFFFF"), (N("Verde fósforo"), "#33FF66"), (N("Ámbar"), "#FFB000"),
        (N("Amarillo"), "#FFFF55"), (N("Cian"), "#55FFFF"), (N("Gris oscuro"), "#555555"), (N("Azul"), "#0000AA"), (N("Negro"), "#000000"),
    ];

    static bool SameColor(string? a, string? b) => DisplayConfig.ParseColor(a) == DisplayConfig.ParseColor(b);

    MenuItem ColorChoices(string header, (string Name, string? Color)[] choices, string? current, string original, Action<string?> set)
    {
        var menu = new MenuItem { Header = header, Icon = Swatch(current ?? original, null) };
        foreach (var (name, color) in choices)
        {
            var item = new MenuItem
            {
                Header = Literal(T(name)), IsCheckable = true, IsChecked = SameColor(color, current),
                Icon = Swatch(color ?? original, null),
            };
            item.Click += (_, _) => set(color);
            menu.Items.Add(item);
        }
        if (!choices.Any(c => SameColor(c.Color, current)))
            menu.Items.Add(new MenuItem { Header = T($"{current} (de config.json)"), IsCheckable = true, IsChecked = true, IsEnabled = false });
        return menu;
    }

    /// <summary>Muestra de color para el menú: el fondo con una "A" del color del texto encima.</summary>
    static UIElement Swatch(string background, string? foreground)
    {
        var border = new Border
        {
            Width = 16, Height = 14, BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x70, 0x70, 0x78)),
            Background = new SolidColorBrush(ToColor(background)),
        };
        if (foreground != null)
            border.Child = new TextBlock
            {
                Text = "A", FontFamily = new FontFamily("Consolas"), FontSize = 11, FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(ToColor(foreground)),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
        return border;
    }

    static Color ToColor(string hex)
    {
        uint argb = DisplayConfig.ParseColor(hex) ?? 0xFF000000;
        return Color.FromRgb((byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
    }

    void SetTextColors(string? background, string? foreground)
    {
        _config.Display.TextBackground = background;
        _config.Display.TextForeground = foreground;
        ConfigStore.Save(_config, _configPath);
    }

    static string AspectName(int w, int h) =>
        w * 3 == h * 4 ? " (4:3)" : w * 4 == h * 5 ? " (5:4)" : w * 10 == h * 16 ? " (16:10)" : Math.Abs(w * 9 - h * 16) <= 16 ? " (16:9)" : "";

    void SetFullScreenResolution(string? resolution)
    {
        _config.Display.FullScreenResolution = resolution;
        ConfigStore.Save(_config, _configPath);
    }

    #endregion

    #region Cambios de hardware

    /// <summary>Opción de menú que se marca si está elegida (las de un mismo submenú se excluyen entre sí).</summary>
    static void AddChoice(MenuItem parent, string header, bool isChecked, Action onClick, bool enabled = true)
    {
        var item = new MenuItem { Header = Literal(header), IsCheckable = true, IsChecked = isChecked, IsEnabled = enabled };
        item.Click += (_, _) => onClick();
        parent.Items.Add(item);
    }

    /// <summary>Texto de menú sin teclas de acceso (el _ se muestra tal cual).</summary>
    static string Literal(string text) => text.Replace("_", "__");

    /// <summary>
    /// Guarda un cambio de tarjeta. Como en un PC real, la máquina lo ve al volver a encenderla: se ofrece hacerlo ya.
    /// </summary>
    void ChangeHardware(Action change)
    {
        change();
        ConfigStore.Save(_config, _configPath);
        if (_session is null) return;
        var answer = MessageDialog.Show(this,
            T("El cambio se aplica al reiniciar la máquina. Se perderá lo que no esté guardado en DOS.\n\n¿Reiniciarla ahora?"),
            T("Cambio de hardware"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes) StartSession();
    }

    #endregion

    #region Menús

    void RefreshVersionMenu()
    {
        VersionMenu.Items.Clear();
        foreach (var (key, profile) in _config.Profiles)
        {
            var paths = new List<string>();
            if (profile.HardDisk is { } hd) paths.Add($"C: {hd}{(File.Exists(hd) ? "" : T("  (no existe)"))}");
            paths.AddRange(profile.Floppies.Select(f => $"A: {f}"));
            var item = new MenuItem
            {
                Header = Literal(string.IsNullOrEmpty(profile.DisplayName) ? key : profile.DisplayName),
                IsCheckable = true,
                IsChecked = key == _config.ActiveProfile,
                Tag = key,
                ToolTip = paths.Count > 0 ? string.Join("\n", paths) : T("Sin imágenes"),
                Icon = Glyph("", "IconMagenta"),
            };
            item.Click += VersionItem_Click;
            VersionMenu.Items.Add(item);
        }
        if (VersionMenu.Items.Count == 0) VersionMenu.Items.Add(new MenuItem { Header = T("(no hay versiones)"), IsEnabled = false });
        VersionMenu.Items.Add(new Separator());

        var add = new MenuItem { Header = T("_Añadir una versión..."), Icon = Glyph("", "IconGreen"), ToolTip = T("Elige la imagen de disco duro (o los disquetes) de la nueva versión") };
        add.Click += (_, _) => OpenVersionSettings(addVersion: true);
        VersionMenu.Items.Add(add);

        string activeName = _config.Active is { } active && !string.IsNullOrEmpty(active.DisplayName) ? active.DisplayName : _config.ActiveProfile;
        var remove = new MenuItem
        {
            Header = Literal(T($"Eliminar «{activeName}»...")),
            Icon = Glyph("", "IconRed"),
            IsEnabled = _config.Profiles.Count > 1 && _config.Active != null,
            ToolTip = T("Quita la versión de la lista; las imágenes no se borran"),
        };
        remove.Click += (_, _) => DeleteActiveVersion();
        VersionMenu.Items.Add(remove);

        var manage = new MenuItem { Header = T("_Gestionar versiones..."), Icon = Glyph("", "IconGray") };
        manage.Click += (_, _) => OpenVersionSettings(addVersion: false);
        VersionMenu.Items.Add(manage);
    }

    void OpenVersionSettings(bool addVersion)
    {
        var dialog = new SettingsWindow(_config, _dataDir, showVersions: true, addVersion: addVersion) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        ApplyConfig(dialog.Config);
    }

    void DeleteActiveVersion()
    {
        if (_config.Active is not { } active || _config.Profiles.Count <= 1) return;
        string name = string.IsNullOrEmpty(active.DisplayName) ? _config.ActiveProfile : active.DisplayName;
        if (MessageDialog.Show(this,
                T($"¿Eliminar la versión «{name}»? Las imágenes de disco no se borran. La máquina se reiniciará con otra versión."),
                T("Versiones"), MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        _config.Profiles.Remove(_config.ActiveProfile);
        _config.ActiveProfile = _config.Profiles.Keys.First();
        ConfigStore.Save(_config, _configPath);
        RefreshVersionMenu();
        StartSession();
    }

    void VersionItem_Click(object sender, RoutedEventArgs e)
    {
        _config.ActiveProfile = (string)((MenuItem)sender).Tag;
        ConfigStore.Save(_config, _configPath);
        RefreshVersionMenu();
        StartSession();
    }

    /// <summary>
    /// Elementos del submenú del disquete (en Unidades y en el botón de la barra): los del perfil activo que están dentro de la aplicación (los que se distribuyen
    /// con ella y los importados) y los usados recientemente. No hay acceso a otras imágenes del equipo.
    /// </summary>
    List<Control> BuildFloppyItems()
    {
        var items = new List<Control>();
        string? current = _session?.FloppyPath;
        var profileFloppies = (_config.Active?.Floppies ?? []).Where(AppPaths.IsInsideApp).ToList();
        var recent = _config.RecentFloppies
            .Where(p => !profileFloppies.Contains(p, StringComparer.OrdinalIgnoreCase) && File.Exists(p))
            .ToList();

        MenuItem Entry(string path)
        {
            var item = new MenuItem
            {
                Header = Path.GetFileName(path).Replace("_", "__"),
                ToolTip = path,
                IsCheckable = true,
                IsChecked = string.Equals(path, current, StringComparison.OrdinalIgnoreCase),
                Tag = path,
                Icon = Glyph("", "IconYellow"),
            };
            item.Click += (_, _) => InsertFloppy(path);
            return item;
        }

        foreach (string path in profileFloppies) items.Add(Entry(path));
        if (recent.Count > 0)
        {
            if (items.Count > 0) items.Add(new Separator());
            items.Add(new MenuItem { Header = T("Recientes"), IsEnabled = false });
            foreach (string path in recent) items.Add(Entry(path));
        }
        if (items.Count == 0) items.Add(new MenuItem { Header = T("(no hay imágenes)"), IsEnabled = false });
        items.Add(new Separator());

        var eject = new MenuItem { Header = T("_Expulsar"), IsEnabled = current != null, Icon = Glyph("", "IconRed") };
        eject.Click += EjectFloppy_Click;
        items.Add(eject);
        return items;
    }

    void Settings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsWindow(_config, _dataDir) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        ApplyConfig(dialog.Config);
    }

    /// <summary>Guarda una configuración nueva y reinicia la máquina con ella (salvo si solo cambia el idioma).</summary>
    void ApplyConfig(EmulatorConfig config)
    {
        if (OnlyLanguageDiffers(config))
        {
            _config.Language = config.Language;
            ConfigStore.Save(_config, _configPath);
            if (_session is null) ScreenMessage.Text = ""; // estaba en el idioma anterior
            ApplyLanguage();
            return;
        }
        StopSession(); // libera las imágenes antes de guardar
        _config = config;
        ConfigStore.Save(_config, _configPath);
        ApplyLanguage();
        StartSession();
    }

    /// <summary>Solo ha cambiado el idioma: no hace falta reiniciar la máquina.</summary>
    bool OnlyLanguageDiffers(EmulatorConfig config)
    {
        if (config.Language == _config.Language) return false;
        var copy = ConfigStore.Deserialize(ConfigStore.Serialize(config));
        copy.Language = _config.Language;
        return ConfigStore.Serialize(copy) == ConfigStore.Serialize(_config);
    }

    /// <summary>
    /// Prepara la instalación de Windows 3.x desde los disquetes de WinWorld: los importa, copia su contenido a
    /// C:\WININST del disco del perfil activo (sobre el overlay) y reinicia la máquina para ejecutar SETUP.
    /// </summary>
    void InstallWindows_Click(object sender, RoutedEventArgs e)
    {
        var profile = _config.Active;
        if (profile?.HardDisk is not { } image || profile.BootFromFloppy)
        {
            MessageDialog.Show(this, T("La versión activa no arranca de un disco duro: elige primero una versión de MS-DOS con disco C:."),
                T("Instalar Windows"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_config.WriteMode == Emu.Storage.DiskWriteMode.Discard)
        {
            MessageDialog.Show(this, T("Los cambios del disco se descartan al apagar, así que la instalación se perdería. " +
                "Cambia el modo de escritura en Configuración para guardar los cambios."),
                T("Instalar Windows"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var open = new OpenFileDialog
        {
            Title = T("Disquetes de instalación de Windows 3.x"),
            Filter = T("Disquetes o archivos comprimidos (*.7z;*.zip;*.rar;*.img;*.ima;*.vfd;*.flp)|*.7z;*.zip;*.rar;*.img;*.ima;*.vfd;*.flp|Todos los ficheros (*.*)|*.*"),
            Multiselect = true,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { } home && Directory.Exists(Path.Combine(home, "Downloads"))
                ? Path.Combine(home, "Downloads") : null,
        };
        if (open.ShowDialog(this) != true) return;

        // Vale el .7z con imágenes de disquete o con los ficheros ya sacados de los discos (así viene el de Windows 3.11 en español)
        Dictionary<string, byte[]> files;
        try
        {
            files = ProgressDialog.Run(this, T("Instalar Windows"), T("Descomprimiendo los disquetes..."),
                dialog => Emu.Storage.InstallSourceReader.Read(open.FileNames, (name, part) => dialog.Report(null, name, part)));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            MessageDialog.Show(this, T($"No se pudieron leer los disquetes:\n{ex.Message}"), T("Instalar Windows"), MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        string where = _config.WriteMode == Emu.Storage.DiskWriteMode.Overlay
            ? T("Se escribe en los cambios del disco; la imagen original no se toca.")
            : T("El modo de escritura es directo: se escribe en la propia imagen.");
        if (MessageDialog.Show(this,
                T($"Se copiarán {files.Count} ficheros de los discos ({files.Values.Sum(d => (long)d.Length) / (1024 * 1024.0):F1} MB) a " +
                $"C:\\WININST de «{profile.DisplayName}» (así el instalador no pide cambiar de disquete) y se añadirá HIMEM.SYS a CONFIG.SYS si falta. ") + where + T("\n\nLa máquina se reinicia. ¿Continuar?"),
                T("Instalar Windows"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        StopSession(); // el disco no puede estar abierto por la máquina mientras se escribe
        WindowsInstaller.SetupStage? result = null;
        string? error = null;
        var writeMode = _config.WriteMode;
        string overlays = Path.Combine(_dataDir, "overlays");
        try
        {
            result = ProgressDialog.Run(this, T("Instalar Windows"), T(@"Copiando los ficheros a C:\WININST..."), dialog =>
            {
                using var disk = Emu.Storage.DiskImage.Open(image, writeMode, overlays);
                return WindowsInstaller.StageSetup(disk, files, (name, part) => dialog.Report(null, name, part));
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
        }
        StartSession();

        if (result is not { } stage)
        {
            MessageDialog.Show(this, T($"No se pudo preparar la instalación: {error}"), T("Instalar Windows"), MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        string cpuNote = _config.Machine.Cpu < Emu.Core.X86.CpuModel.I80386
            ? T("\n\nCambia la CPU a 386 o 486 en Configuración: en el emulador Windows se ha probado en modo 386 mejorado.")
            : "";
        MessageDialog.Show(this,
            T($"Copiados {stage.Files} ficheros a C:\\WININST.") + (stage.ConfigChange is { } c ? $"\n{c}" : "") +
            T($"\n\nCuando aparezca el prompt de DOS escribe:\n\n    {stage.Command}\n\n" +
            $"y sigue el programa de instalación (instala en C:\\WINDOWS). Al acabar puedes borrar los ficheros de instalación con " +
            $"DELTREE C:\\WININST. Después: CD \\WINDOWS y WIN.") + cpuNote,
            T("Instalar Windows"), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    const string WindowsDownloadUrl = "https://winworldpc.com/product/windows-3/311";

    void WindowsDownload_Click(object sender, RoutedEventArgs e)
    {
        MessageDialog.Show(this,
            T("Se abre en el navegador una página externa, ajena a esta aplicación. Elige la versión de Windows 3.11 y el idioma que quieras y descárgala (vale el " +
            ".7z con imágenes de disquete o con sus ficheros). Después usa «Instalar Windows 3.x desde disquetes...» con lo descargado."),
            T("Descargar Windows"), MessageBoxButton.OK, MessageBoxImage.Information);
        Process.Start(new ProcessStartInfo(WindowsDownloadUrl) { UseShellExecute = true });
    }

    const string DosDownloadUrl = "https://winworldpc.com/product/ms-dos";

    /// <summary>Versiones de MS-DOS en WinWorld (nombre y página). Sin versión, la página es la de MS-DOS 1.x.</summary>
    static readonly (string Name, string Page)[] DosDownloads =
    [
        (N("MS-DOS 6.22 (recomendada)"), "622"),
        ("MS-DOS 6.21", "621"),
        ("MS-DOS 6.20", "620"),
        ("MS-DOS 6.0", "6x"),
        ("MS-DOS 5.0", "50"),
        ("MS-DOS 4.0x", "4x"),
        ("MS-DOS 3.31", "331"),
    ];

    IEnumerable<MenuItem> DosDownloadItems() => DosDownloads.Select(d =>
    {
        var item = new MenuItem { Header = T(d.Name) };
        item.Click += (_, _) => OpenDosDownload($"{DosDownloadUrl}/{d.Page}");
        return item;
    });

    /// <summary>El botón de la bienvenida despliega las versiones debajo de él.</summary>
    void WelcomeDownload_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var item in DosDownloadItems()) menu.Items.Add(item);
        menu.IsOpen = true;
    }

    void OpenDosDownload(string url)
    {
        MessageDialog.Show(this,
            T("Se abre en el navegador una página externa, ajena a esta aplicación. Elige la versión y el idioma, y descarga la variante de disquetes de " +
            "3,5\" (1,44 MB). Después usa «Importar disquetes de MS-DOS...» con el .7z descargado: se crea una versión " +
            "con esos disquetes y un disco duro nuevo, y arranca la instalación."),
            T("Descargar MS-DOS"), MessageBoxButton.OK, MessageBoxImage.Information);
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    /// <summary>
    /// Importa un juego de disquetes de instalación (el .7z de WinWorld, un .zip, una carpeta o las imágenes sueltas)
    /// a la carpeta de datos, crea un perfil con ellos y ofrece instalarlo en un disco duro nuevo.
    /// </summary>
    void ImportFloppies_Click(object sender, RoutedEventArgs e)
    {
        var open = new OpenFileDialog
        {
            Title = T("Disquetes de instalación de MS-DOS"),
            Filter = T("Disquetes o archivos comprimidos (*.7z;*.zip;*.rar;*.img;*.ima;*.vfd;*.flp)|*.7z;*.zip;*.rar;*.img;*.ima;*.vfd;*.flp|Todos los ficheros (*.*)|*.*"),
            Multiselect = true,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { } home && Directory.Exists(Path.Combine(home, "Downloads"))
                ? Path.Combine(home, "Downloads") : null,
        };
        if (open.ShowDialog(this) != true) return;

        Emu.Storage.FloppySet set;
        try
        {
            Cursor = System.Windows.Input.Cursors.Wait;
            set = Emu.Storage.FloppySetImporter.Import(open.FileNames, Path.Combine(_dataDir, "disquetes"));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException
                                       or NotSupportedException or ArgumentException || ex.GetType().Namespace?.StartsWith("SharpCompress") == true)
        {
            MessageDialog.Show(this, T($"No se pudieron importar los disquetes:\n{ex.Message}"), T("Importar disquetes"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        finally { Cursor = null; }

        var config = ConfigStore.Deserialize(ConfigStore.Serialize(_config));
        string baseKey = set.Version is null ? "importado" : set.Version + (set.Language is null ? "" : "-" + set.Language[..Math.Min(2, set.Language.Length)]);
        string key = baseKey;
        for (int n = 2; config.Profiles.ContainsKey(key); n++) key = $"{baseKey}-{n}";
        var profile = new DosProfile { DisplayName = set.DisplayName, Floppies = [.. set.Images] };
        config.Profiles[key] = profile;

        string list = string.Join("\n", set.Images.Select(p => "  " + Path.GetFileName(p)));
        var answer = MessageDialog.Show(this,
            T($"Importados {set.Images.Count} disquetes en la versión «{set.DisplayName}»:\n{list}\n\n" +
            $"¿Crear ahora un disco duro nuevo e instalar MS-DOS en él?"),
            T("Importar disquetes"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes)
        {
            var dialog = new NewDiskDialog(Path.Combine(_dataDir, "discos"), [new(key, profile)]) { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                profile.HardDisk = dialog.CreatedPath;
                profile.BootFromFloppy = true;
                config.ActiveProfile = key;
                ApplyConfig(config);
                return;
            }
        }
        // Sin instalar: el perfil queda con sus disquetes para usarlos con «Instalar MS-DOS en un disco nuevo»
        _config = config;
        ConfigStore.Save(_config, _configPath);
        RefreshVersionMenu();
    }

    void InstallDos_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new NewDiskDialog(Path.Combine(_dataDir, "discos"), _config.Profiles) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.SourceProfile is not { } sourceKey) return;

        var source = _config.Profiles[sourceKey];
        var config = ConfigStore.Deserialize(ConfigStore.Serialize(_config));
        string key = $"{sourceKey}-nuevo";
        for (int n = 2; config.Profiles.ContainsKey(key); n++) key = $"{sourceKey}-nuevo{n}";
        config.Profiles[key] = new DosProfile
        {
            DisplayName = T($"{source.DisplayName} (instalación nueva)"),
            HardDisk = dialog.CreatedPath,
            Floppies = [.. source.Floppies],
            BootFromFloppy = true,
        };
        config.ActiveProfile = key;
        ApplyConfig(config);
    }

    /// <summary>Submenú del disco duro C: (en Unidades): la imagen, los cambios del overlay y qué hacer con ellos.</summary>
    void FillHardDiskMenu(MenuItem menu)
    {
        menu.Items.Clear();
        string? image = _session?.HardDiskPath ?? _config.Active?.HardDisk;
        if (image is null)
        {
            menu.Items.Add(new MenuItem { Header = T("(la versión no tiene disco duro)"), IsEnabled = false });
            return;
        }

        menu.Items.Add(new MenuItem { Header = image.Replace("_", "__"), IsEnabled = false, Icon = Glyph("", "IconYellow") });
        if (_config.WriteMode != Emu.Storage.DiskWriteMode.Overlay)
        {
            menu.Items.Add(new MenuItem
            {
                Header = _config.WriteMode == Emu.Storage.DiskWriteMode.WriteThrough
                    ? T("Los cambios se escriben directamente en la imagen")
                    : T("Los cambios se descartan al apagar"),
                IsEnabled = false,
            });
            return;
        }

        string overlay = Emu.Storage.DiskImage.OverlayPathFor(image, Path.Combine(_dataDir, "overlays"));
        int sectors = Emu.Storage.DiskMaintenance.OverlaySectors(overlay);
        menu.Items.Add(new MenuItem
        {
            Header = sectors == 0 ? T("Sin cambios respecto a la imagen original") : T($"{sectors:N0} sectores modificados ({sectors / 2:N0} KB)"),
            IsEnabled = false,
        });
        menu.Items.Add(new Separator());

        var commit = new MenuItem { Header = T("_Guardar los cambios en la imagen original..."), IsEnabled = sectors > 0, Icon = Glyph("", "IconBlue") };
        commit.Click += (_, _) => CommitOverlay(image, overlay, sectors);
        menu.Items.Add(commit);

        var discard = new MenuItem { Header = T("_Descartar los cambios (volver a la imagen original)..."), IsEnabled = sectors > 0, Icon = Glyph("", "IconRed") };
        discard.Click += (_, _) => DiscardOverlay(overlay);
        menu.Items.Add(discard);
    }

    void CommitOverlay(string image, string overlay, int sectors)
    {
        if (MessageDialog.Show(this,
                T($"Se escribirán {sectors:N0} sectores en\n{image}\n\nLa imagen quedará como la ve DOS ahora y no se podrá volver atrás. La máquina se reiniciará."),
                T("Guardar los cambios"), MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        StopSession();
        try
        {
            int written = Emu.Storage.DiskMaintenance.CommitOverlay(image, overlay);
            MessageDialog.Show(this, T($"{written:N0} sectores guardados en la imagen."), T("Guardar los cambios"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            MessageDialog.Show(this, ex.Message, T("Guardar los cambios"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        StartSession();
    }

    void DiscardOverlay(string overlay)
    {
        if (MessageDialog.Show(this, T("Se perderán todos los cambios hechos desde DOS en el disco duro. La máquina se reiniciará."),
                T("Descartar los cambios"), MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        StopSession();
        Emu.Storage.DiskMaintenance.DiscardOverlay(overlay);
        StartSession();
    }

    /// <summary>Título de una sección de Unidades, separada de la anterior por una línea.</summary>
    void AddDrivesSection(string title)
    {
        if (DrivesMenu.Items.Count > 0) DrivesMenu.Items.Add(new Separator());
        DrivesMenu.Items.Add(new MenuItem { Header = title, IsEnabled = false, FontWeight = FontWeights.SemiBold });
    }

    /// <summary>Menú Unidades, por secciones: disquete A:, CD-ROM, disco duro C: y unidades montadas.</summary>
    void DrivesMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (!OpenedItself(sender, e)) return;
        DrivesMenu.Items.Clear();

        AddDrivesSection(T("Disquete"));
        string inserted = _session?.FloppyPath is { } path ? Literal(Path.GetFileName(path)) : T("vacío");
        var floppy = new MenuItem { Header = T($"_A:  disquete  ({inserted})"), Icon = Glyph("\uE74E", "IconYellow") };
        foreach (var item in BuildFloppyItems()) floppy.Items.Add(item);
        DrivesMenu.Items.Add(floppy);

        AddDrivesSection("CD-ROM");
        DrivesMenu.Items.Add(CdRomMenu());

        AddDrivesSection(T("Disco duro"));
        var hardDisk = new MenuItem { Header = T("_C:  disco duro"), Icon = Glyph("", "IconYellow") };
        FillHardDiskMenu(hardDisk);
        DrivesMenu.Items.Add(hardDisk);

        AddDrivesSection(T("Unidades montadas"));
        foreach (var mount in _config.Mounts.OrderBy(m => m.Letter))
        {
            char letter = char.ToUpperInvariant(mount.Letter);
            var item = new MenuItem
            {
                Header = $"{letter}:  {mount.Path.Replace("_", "__")}{(mount.IsArchive ? "  (zip)" : "")}{(mount.ReadOnly ? T("  (solo lectura)") : "")}",
                Icon = Glyph("", Directory.Exists(mount.Path) || mount.IsArchive ? "IconYellow" : "IconRed"),
            };
            var open = new MenuItem { Header = T("_Abrir en el Explorador"), Icon = Glyph("", "IconYellow") };
            string folder = mount.IsArchive ? Emu.Storage.ArchiveDrive.FolderFor(mount.Path, EmulatorSession.ArchiveCache(_dataDir)) : mount.Path;
            open.Click += (_, _) => { if (Directory.Exists(folder)) Shell.OpenFolder(folder); };
            var remove = new MenuItem { Header = T("_Quitar la unidad"), Icon = Glyph("", "IconRed") };
            remove.Click += (_, _) => RemoveMount(mount);
            var change = new MenuItem
            {
                Header = mount.IsArchive ? T("_Cambiar de zip...") : T("_Cambiar de carpeta..."),
                Icon = Glyph("", "IconGreen"),
                ToolTip = T("Sin reiniciar, como quien cambia de disco"),
            };
            change.Click += (_, _) => ChangeMountSource(mount);
            item.Items.Add(change);
            item.Items.Add(open);
            item.Items.Add(remove);
            if (mount.IsArchive)
            {
                var reExtract = new MenuItem { Header = T("_Volver a extraer (descarta lo guardado)"), Icon = Glyph("", "IconYellow") };
                reExtract.Click += (_, _) => ReExtractMount(mount);
                item.Items.Add(reExtract);
            }
            DrivesMenu.Items.Add(item);
        }
        var add = new MenuItem { Header = T("_Montar una carpeta o un zip..."), Icon = Glyph("", "IconGreen") };
        add.Click += AddMount_Click;
        DrivesMenu.Items.Add(add);
    }

    /// <summary>Submenú del CD-ROM: insertar o expulsar una imagen ISO, y activar o quitar la unidad.</summary>
    MenuItem CdRomMenu()
    {
        var cd = _config.CdRom;
        char letter = _session?.CdDrive?.Letter ?? cd.ResolveLetter(_config.Mounts.Select(m => m.Letter));
        string state = !cd.Enabled ? T("sin instalar") : cd.Image is { } image ? Path.GetFileName(image) : T("vacío");
        var menu = new MenuItem
        {
            Header = cd.Enabled ? $"_{letter}:  CD-ROM  ({Literal(state)})" : T("CD-ROM  (sin instalar)"),
            Icon = Glyph("", cd.Enabled ? "IconCyan" : "IconGray"),
        };
        if (cd.Enabled)
        {
            var insert = new MenuItem { Header = T("_Insertar una imagen (ISO o CUE/BIN)..."), Icon = Glyph("", "IconGreen"), IsEnabled = _session?.CdDrive != null };
            insert.Click += (_, _) => InsertCdDialog();
            var eject = new MenuItem { Header = T("_Expulsar"), Icon = Glyph("", "IconRed"), IsEnabled = _session?.CdDrive != null && cd.Image != null };
            eject.Click += (_, _) => InsertCd(null);
            menu.Items.Add(insert);
            menu.Items.Add(eject);
            menu.Items.Add(new Separator());
            var remove = new MenuItem { Header = T("_Quitar la unidad de CD-ROM"), Icon = Glyph("", "IconGray") };
            remove.Click += (_, _) => SetCdRomEnabled(false);
            menu.Items.Add(remove);
            menu.Items.Add(new MenuItem
            {
                Header = T("MSCDEX está emulado: no hace falta cargar nada en CONFIG.SYS ni AUTOEXEC.BAT"),
                IsEnabled = false,
            });
        }
        else
        {
            var add = new MenuItem { Header = T("_Instalar una unidad de CD-ROM"), Icon = Glyph("", "IconGreen") };
            add.Click += (_, _) => SetCdRomEnabled(true);
            menu.Items.Add(add);
        }
        return menu;
    }

    void InsertCdDialog()
    {
        var dialog = new OpenFileDialog
        {
            Title = T("Insertar un CD (imagen ISO o CUE/BIN)"),
            Filter = T("Imágenes de CD (*.iso;*.cue;*.bin)|*.iso;*.cue;*.bin|Todos (*.*)|*.*"),
        };
        if (_config.CdRom.Image is { } last && Path.GetDirectoryName(last) is { } folder && Directory.Exists(folder))
            dialog.InitialDirectory = folder;
        if (dialog.ShowDialog(this) == true) InsertCd(dialog.FileName);
    }

    void InsertCd(string? path)
    {
        if (_session is null) return;
        try
        {
            _session.InsertCd(path);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            MessageDialog.Show(this, T($"No se pudo insertar el CD:\n{ex.Message}"), "CD-ROM", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _config.CdRom.Image = path; // se vuelve a insertar al arrancar
        ConfigStore.Save(_config, _configPath);
        RefreshStatus();
    }

    void SetCdRomEnabled(bool enabled)
    {
        ChangeHardware(() => _config.CdRom.Enabled = enabled); // la unidad se instala al arrancar DOS
    }

    void AddMount_Click(object sender, RoutedEventArgs e)
    {
        // La letra del CD-ROM tampoco se ofrece
        var used = _config.Mounts.Select(m => m.Letter).ToList();
        if (_session?.CdDrive is { } cd) used.Add(cd.Letter);
        var dialog = new MountDialog(used) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        if (dialog.IsArchive && !ExtractArchive(dialog.FolderPath)) return;
        var mount = new DriveMount { Letter = dialog.Letter, Path = dialog.FolderPath, ReadOnly = dialog.IsReadOnly };
        _config.Mounts.Add(mount);
        ConfigStore.Save(_config, _configPath);
        HotMount(mount);
    }

    /// <summary>Monta la unidad en la máquina en marcha, sin reiniciar (si no hay máquina, se monta al encenderla).</summary>
    void HotMount(DriveMount mount)
    {
        if (_session is null) { RefreshStatus(); return; }
        if (!_session.CanHotMount)
        {
            StartSession();
            return;
        }
        try { _session.Mount(mount); }
        catch (Exception ex) when (EmulatorSession.IsMountError(ex))
        {
            MessageDialog.Show(this, T($"No se pudo montar {char.ToUpperInvariant(mount.Letter)}:\n{ex.Message}"), T("Unidades"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        RefreshStatus();
    }

    /// <summary>Cambia el zip (o la carpeta) de una unidad sin reiniciar, como quien cambia de disco.</summary>
    void ChangeMountSource(DriveMount mount)
    {
        string? path;
        if (mount.IsArchive)
        {
            var open = new OpenFileDialog
            {
                Title = T($"Archivo comprimido para {char.ToUpperInvariant(mount.Letter)}:"),
                Filter = T("Archivos comprimidos (*.zip;*.7z;*.rar)|*.zip;*.7z;*.rar|Todos (*.*)|*.*"),
            };
            if (Path.GetDirectoryName(mount.Path) is { } dir && Directory.Exists(dir)) open.InitialDirectory = dir;
            if (open.ShowDialog(this) != true) return;
            path = open.FileName;
            if (!Emu.Storage.ArchiveDrive.IsArchive(path))
            {
                MessageDialog.Show(this, T("Elige un archivo .zip, .7z o .rar."), T("Unidades"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (!ExtractArchive(path)) return;
        }
        else
        {
            var open = new OpenFolderDialog { Title = T($"Carpeta para {char.ToUpperInvariant(mount.Letter)}:") };
            if (Directory.Exists(mount.Path)) open.InitialDirectory = mount.Path;
            if (open.ShowDialog(this) != true) return;
            path = open.FolderName;
        }
        mount.Path = path;
        ConfigStore.Save(_config, _configPath);
        HotMount(mount); // sustituye a la unidad que había en esa letra
    }

    /// <summary>Extrae (o comprueba la copia ya extraída de) un archivo comprimido. False si falla, tras avisar.</summary>
    bool ExtractArchive(string archivePath)
    {
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            Emu.Storage.ArchiveDrive.Prepare(archivePath, EmulatorSession.ArchiveCache(_dataDir));
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException
                                       or NotSupportedException || ex.GetType().Namespace?.StartsWith("SharpCompress") == true)
        {
            Mouse.OverrideCursor = null;
            MessageDialog.Show(this, T($"No se pudo extraer {Path.GetFileName(archivePath)}:\n{ex.Message}"), T("Unidades"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        finally { Mouse.OverrideCursor = null; }
    }

    /// <summary>Descarta la copia extraída de un zip montado (y lo que se hubiera guardado en ella) y la extrae de nuevo.</summary>
    async void ReExtractMount(DriveMount mount)
    {
        if (MessageDialog.Show(this,
                T($"Se borrará la copia extraída de {Path.GetFileName(mount.Path)}, con todo lo que se haya guardado en " +
                $"{char.ToUpperInvariant(mount.Letter)}: (partidas, configuración), y se extraerá otra vez. ¿Continuar?"),
                T("Unidades"), MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        // Se desmonta antes de borrar: así se cierran los ficheros que DOS tuviera abiertos en ella
        if (_session is { CanHotMount: true } session)
        {
            session.Unmount(mount.Letter);
            await session.Sync();
        }
        try { Emu.Storage.ArchiveDrive.Delete(mount.Path, EmulatorSession.ArchiveCache(_dataDir)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageDialog.Show(this, T($"No se pudo borrar la copia extraída:\n{ex.Message}"), T("Unidades"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        if (ExtractArchive(mount.Path)) HotMount(mount);
    }

    void RemoveMount(DriveMount mount)
    {
        string zipNote = mount.IsArchive ? T(" La copia extraída (con lo que se haya guardado) se conserva por si la vuelves a montar.") : "";
        if (MessageDialog.Show(this,
                T($"¿Quitar la unidad {char.ToUpperInvariant(mount.Letter)}:? Si un programa tiene ficheros abiertos en ella, se cerrarán.{zipNote}"),
                T("Unidades"), MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        _config.Mounts.Remove(mount);
        ConfigStore.Save(_config, _configPath);
        if (_session is null) { RefreshStatus(); return; }
        if (!_session.CanHotMount) { StartSession(); return; }
        _session.Unmount(mount.Letter);
        RefreshStatus();
    }

    /// <summary>Botón "Disquete" de la barra: despliega las mismas imágenes que Unidades → A:.</summary>
    void OpenFloppy_Click(object sender, RoutedEventArgs e)
    {
        var button = (FrameworkElement)sender;
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var item in BuildFloppyItems()) menu.Items.Add(item);
        menu.IsOpen = true;
    }

    void EjectFloppy_Click(object sender, RoutedEventArgs e) => InsertFloppy(null);

    void InsertFloppy(string? path)
    {
        if (_session is null) return;
        try
        {
            _session.InsertFloppy(path);
            if (path != null)
            {
                _config.AddRecentFloppy(path);
                ConfigStore.Save(_config, _configPath);
            }
        }
        catch (Exception ex)
        {
            MessageDialog.Show(this, ex.Message, T("Disquete"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        RefreshStatus();
    }

    void PowerOn_Click(object sender, RoutedEventArgs e) => StartSession();

    void PowerOff_Click(object sender, RoutedEventArgs e)
    {
        StopSession();
        ScreenImage.Source = _bitmap = null;
        ScreenMessage.Text = T("Máquina apagada. Máquina > Encender para arrancar.");
    }

    void PowerToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null) PowerOn_Click(sender, e);
        else PowerOff_Click(sender, e);
    }

    void CtrlAltDel_Click(object sender, RoutedEventArgs e) => _session?.CtrlAltDel();

    /// <summary>
    /// Reiniciar es apagar y encender: se vuelve a crear la máquina y a preparar los discos (fin de la instalación,
    /// 4DOS, LASTDRIVE, SET BLASTER...). Un reinicio en frío dentro de la misma máquina no hacía nada de eso y confundía.
    /// </summary>
    void Restart_Click(object sender, RoutedEventArgs e) => StartSession();

    /// <summary>Pausa o reanuda la máquina (menú Máquina y botón de la barra).</summary>
    void PauseToggle_Click(object sender, RoutedEventArgs e)
    {
        _paused = !_paused;
        if (_session != null) _session.Runner.Paused = _paused;
        if (_paused) _midi.Silence();
        RefreshStatus();
    }

    bool _paused;

    #region Instantáneas

    string SnapshotDir => EmulatorSession.SnapshotDirectory(_dataDir);

    void SnapshotsMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource != SnapshotsMenu) return;
        SnapshotsMenu.Items.Clear();
        var save = new MenuItem { Header = T("_Guardar el estado ahora"), IsEnabled = _session != null, Icon = Glyph("", "IconGreen") };
        save.Click += async (_, _) => await SaveSnapshot();
        SnapshotsMenu.Items.Add(save);
        AddQuickSnapshotItems();
        SnapshotsMenu.Items.Add(new Separator());

        var files = Directory.Exists(SnapshotDir)
            ? new DirectoryInfo(SnapshotDir).GetFiles("*" + Emu.Machine.Snapshots.MachineSnapshot.Extension)
                .OrderByDescending(f => f.LastWriteTime).ToList()
            : [];
        if (files.Count == 0)
            SnapshotsMenu.Items.Add(new MenuItem { Header = T("(no hay instantáneas guardadas)"), IsEnabled = false });
        foreach (var file in files.Take(12))
        {
            var item = new MenuItem { Header = Literal(Path.GetFileNameWithoutExtension(file.Name)), Icon = Glyph("", "IconCyan") };
            item.Click += (_, _) => LoadSnapshot(file.FullName);
            SetSnapshotPreview(item, file.FullName);
            SnapshotsMenu.Items.Add(item);
        }
        SnapshotsMenu.Items.Add(new Separator());
        var open = new MenuItem { Header = T("_Cargar otra..."), Icon = Glyph("", "IconYellow") };
        open.Click += (_, _) =>
        {
            var dialog = new OpenFileDialog
            {
                Title = T("Cargar una instantánea"),
                Filter = T($"Instantáneas (*{Emu.Machine.Snapshots.MachineSnapshot.Extension})|*{Emu.Machine.Snapshots.MachineSnapshot.Extension}"),
                InitialDirectory = Directory.Exists(SnapshotDir) ? SnapshotDir : null,
            };
            if (dialog.ShowDialog(this) == true) LoadSnapshot(dialog.FileName);
        };
        SnapshotsMenu.Items.Add(open);
        var delete = new MenuItem { Header = T($"_Borrar las instantáneas ({files.Count})..."), IsEnabled = files.Count > 0, Icon = Glyph("", "IconRed") };
        delete.Click += (_, _) =>
        {
            if (MessageDialog.Show(this, T($"¿Borrar las {files.Count} instantáneas guardadas?"), T("Instantáneas"),
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            foreach (var f in files)
            {
                try { f.Delete(); }
                catch (IOException) { }
            }
        };
        SnapshotsMenu.Items.Add(delete);
    }

    async Task SaveSnapshot()
    {
        if (_session is null) return;
        var previous = Cursor;
        Cursor = System.Windows.Input.Cursors.Wait;
        try
        {
            string path = await _session.SaveSnapshot(_dataDir, SnapshotThumbnail());
            ScreenMessage.Text = "";
            ValidationStatus.Text = T($"Instantánea guardada: {Path.GetFileNameWithoutExtension(path)}");
        }
        catch (Exception ex)
        {
            MessageDialog.Show(this, T($"No se pudo guardar la instantánea:\n{ex.Message}"), T("Instantáneas"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            Cursor = previous;
        }
    }

    void LoadSnapshot(string path, bool confirm = true)
    {
        Emu.Machine.Snapshots.SnapshotInfo info;
        try
        {
            using var file = File.OpenRead(path);
            info = Emu.Machine.Snapshots.MachineSnapshot.ReadInfo(file);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            MessageDialog.Show(this, T($"No se pudo leer la instantánea:\n{ex.Message}"), T("Instantáneas"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        string disk = info.HardDisk is { Mode: Emu.Storage.DiskWriteMode.Overlay }
            ? T("\n\nEl disco C: volverá a como estaba entonces: se perderán los cambios hechos después en C: (el overlay actual se guarda como copia «.antes-de-instantanea»).")
            : "";
        if (_session != null && confirm && MessageDialog.Show(this,
                T($"¿Cargar la instantánea del {info.Created:d/M/yyyy HH:mm:ss}?\n{info.Description}\n\nLo que hay ahora en la máquina se perderá.{disk}"),
                T("Instantáneas"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        StartSession(() => EmulatorSession.Restore(_config, _dataDir, path));
    }

    #endregion

    void FullScreen_Click(object sender, RoutedEventArgs e) => ToggleFullScreen();

    void ReloadConfig_Click(object sender, RoutedEventArgs e)
    {
        LoadConfig();
        StartSession();
    }

    void HelpKeyboard_Click(object sender, RoutedEventArgs e) => new KeyboardHelpWindow { Owner = this }.ShowDialog();

    void About_Click(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    void Exit_Click(object sender, RoutedEventArgs e) => Close();

    #endregion

    void RefreshStatus()
    {
        bool on = _session != null;
        PowerOnItem.IsEnabled = !on;
        PowerOffItem.IsEnabled = on;
        PowerText.Text = on ? T("Apagar") : T("Encender");
        PowerGlyph.Text = on ? "" : "";
        PowerGlyph.Foreground = (Brush)FindResource(on ? "IconRed" : "IconGreen");
        bool paused = _session?.Runner.Paused == true;
        PauseText.Text = paused ? T("Reanudar") : T("Pausa");
        PauseItem.Header = paused ? T("_Reanudar") : T("_Pausa");
        PauseGlyph.Text = paused ? "" : "";
        PauseItemGlyph.Text = PauseGlyph.Text;

        if (_session is null)
        {
            ProfileStatus.Text = _config.Active?.DisplayName ?? T("Sin versión");
            SpeedStatus.Text = T("apagada");
            FloppyStatus.Text = "A: —";
        }
        else
        {
            ProfileStatus.Text = _session.Description;
            var runner = _session.Runner;
            double now = _clock.Elapsed.TotalMilliseconds, span = Math.Max(1, now - _lastStatusMs);
            string frames = $" · {_framesShown * 1000 / span:F0} fps ({(_framesShown == 0 ? 0 : _renderMs / _framesShown):F1} ms)";
            _framesShown = 0;
            _renderMs = 0;
            _lastStatusMs = now;
            frames += SpeedNote();
            SpeedStatus.Text = paused ? T("en pausa")
                : runner.SpeedPercent < 95 ? T($"{runner.Mips:F1} MIPS · CPU al {runner.SpeedPercent:F0} % de lo configurado{frames}{T(DebugBuildNote)}{DebuggerNote}")
                : $"{runner.Mips:F1} MIPS{frames}{T(DebugBuildNote)}{DebuggerNote}";
            FloppyStatus.Text = "A: " + (_session.FloppyPath is { } f ? Path.GetFileName(f) : T("vacía"));
        }

        var redirector = _session?.Machine.Redirector;
        DrivesStatus.Text = _config.Mounts.Count == 0 ? T("sin unidades")
            : string.Join(" ", _config.Mounts.Select(m => $"{char.ToUpperInvariant(m.Letter)}:"))
              + (redirector is { Installed: false } ? T(" (esperando a DOS)") : "");

        var problems = ConfigStore.Validate(_config).ToList();
        if (_config.Profiles.Count == 0) problems.Insert(0, T("Sin MS-DOS: Archivo → Importar disquetes de MS-DOS"));
        if (_session?.Warning is { } warning) problems.Insert(0, warning);
        if (redirector?.Problem is { } problem) problems.Insert(0, problem);
        ValidationStatus.Text = problems.Count == 0 ? T("Configuración correcta") : problems[0];
        ValidationStatus.ToolTip = problems.Count == 0 ? null : string.Join("\n", problems);
        ValidationGlyph.Text = problems.Count == 0 ? "" : "";
        ValidationGlyph.Foreground = (Brush)FindResource(problems.Count == 0 ? "IconGreen" : "IconYellow");
    }
}
