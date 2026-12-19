using System.IO;
using System.Windows;
using System.Windows.Controls;
using Emu.Config;
using Emu.Core;
using Emu.Core.X86;
using Emu.Storage;
using Microsoft.Win32;

namespace Emu.App.Dialogs;

/// <summary>Configuración de la máquina, los perfiles (versiones de DOS), el modo de escritura de los discos y el idioma.</summary>
public partial class SettingsWindow : Window
{
    /// <summary>Velocidades de referencia (instrucciones por milisegundo, aproximadas a las de la época).</summary>
    static readonly (string Name, int Value)[] SpeedPresets =
    [
        (N("IBM PC/XT 8088 a 4,77 MHz"), 330),
        (N("PC/AT 286 a 12 MHz"), 1500),
        (N("386SX a 16 MHz"), 3000),
        (N("386DX a 33 MHz"), 8000),
        (N("386DX a 40 MHz"), 10000),
        (N("486DX2 a 66 MHz"), 20000),
        (N("486DX4 a 100 MHz (si el PC da abasto)"), 30000),
        (N("Personalizada"), 0),
    ];

    /// <summary>Cada idioma, con su propio nombre.</summary>
    static readonly (UiLanguage Language, string Name)[] Languages =
        [(UiLanguage.Spanish, "Español"), (UiLanguage.English, "English")];

    sealed class ProfileItem(string key, DosProfile profile)
    {
        public string Key { get; } = key;
        public DosProfile Profile { get; } = profile;
        public override string ToString() => string.IsNullOrWhiteSpace(Profile.DisplayName) ? Key : Profile.DisplayName;
    }

    readonly string _disksDir;
    bool _loading;

    /// <param name="showVersions">Abrir en la pestaña Versiones (desde el menú Versión).</param>
    /// <param name="addVersion">Además, empezar añadiendo una versión nueva (pide su imagen).</param>
    public SettingsWindow(EmulatorConfig config, string dataDir, bool showVersions = false, bool addVersion = false)
    {
        InitializeComponent();
        // Se trabaja sobre una copia: Cancelar no cambia nada
        Config = ConfigStore.Deserialize(ConfigStore.Serialize(config));
        _disksDir = Path.Combine(dataDir, "discos");
        OverlayDirText.Text = T($"Carpeta de los overlays: {Path.Combine(dataDir, "overlays")}");
        LoadMachine();
        LoadProfiles(Config.ActiveProfile);
        (Config.WriteMode switch
        {
            DiskWriteMode.WriteThrough => ModeWriteThrough,
            DiskWriteMode.Discard => ModeDiscard,
            _ => ModeOverlay,
        }).IsChecked = true;
        foreach (var (language, name) in Languages)
            LanguageBox.Items.Add(new ComboBoxItem { Content = name, Tag = language, IsSelected = language == Config.Language });
        if (showVersions || addVersion) Tabs.SelectedItem = VersionsTab;
        if (addVersion) Loaded += (_, _) => AddVersion();
    }

    /// <summary>Configuración resultante (válida solo si el diálogo devuelve true).</summary>
    public EmulatorConfig Config { get; }

    #region Máquina

    void LoadMachine()
    {
        _loading = true;
        foreach (var cpu in new[] { CpuModel.I8086, CpuModel.I80186, CpuModel.I80286, CpuModel.I80386, CpuModel.I80486 })
            CpuBox.Items.Add(new ComboBoxItem { Content = CpuName(cpu), Tag = cpu, IsSelected = cpu == Config.Machine.Cpu });
        if (CpuBox.SelectedIndex < 0) CpuBox.SelectedIndex = 3;

        foreach (int mb in new[] { 1, 2, 4, 8, 16, 32, 64 })
            MemoryBox.Items.Add(new ComboBoxItem { Content = $"{mb} MB", Tag = mb, IsSelected = mb == Config.Machine.MemoryMB });
        if (MemoryBox.SelectedIndex < 0) MemoryBox.SelectedIndex = 5; // 32 MB

        foreach (var (name, value) in SpeedPresets)
            SpeedBox.Items.Add(new ComboBoxItem { Content = value > 0 ? T($"{T(name)}  ({value:N0})") : T(name), Tag = value });
        SpeedText.Text = Config.Machine.CyclesPerMs.ToString();
        FourDosBox.IsChecked = Config.Machine.Use4Dos;
        SelectSpeedPreset(Config.Machine.CyclesPerMs);
        _loading = false;
        UpdateMemoryHint();
    }

    static string CpuName(CpuModel cpu) => cpu switch
    {
        CpuModel.I8086 => "8086 (PC/XT)",
        CpuModel.I80186 => "80186",
        CpuModel.I80286 => "80286 (PC/AT)",
        CpuModel.I80386 => T("80386 (modo protegido, V86, paginación)"),
        _ => T("80486 (sin coprocesador: BSWAP, XADD, CMPXCHG)"),
    };

    void SelectSpeedPreset(int value)
    {
        int index = Array.FindIndex(SpeedPresets, p => p.Value == value);
        SpeedBox.SelectedIndex = index >= 0 ? index : SpeedPresets.Length - 1;
    }

    void SpeedBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || SpeedBox.SelectedItem is not ComboBoxItem { Tag: int value } || value == 0) return;
        _loading = true;
        SpeedText.Text = value.ToString();
        _loading = false;
    }

    void SpeedText_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || !int.TryParse(SpeedText.Text, out int value)) return;
        _loading = true;
        SelectSpeedPreset(value);
        _loading = false;
    }

    void CpuBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateMemoryHint();

    void UpdateMemoryHint()
    {
        if (MemoryHint is null || CpuBox.SelectedItem is not ComboBoxItem { Tag: CpuModel cpu }) return;
        MemoryHint.Text = cpu switch
        {
            <= CpuModel.I80186 => T("El 8086/80186 solo direcciona 1 MB: se usan 640 KB de memoria convencional."),
            CpuModel.I80286 => T("El 286 direcciona hasta 16 MB."),
            _ => T("Por encima de 1 MB es memoria extendida (XMS con HIMEM.SYS, EMS con EMM386)."),
        };
        MemoryBox.IsEnabled = cpu > CpuModel.I80186;
    }

    #endregion

    #region Versiones (perfiles de la configuración)

    ProfileItem? Selected => ProfileList.SelectedItem as ProfileItem;

    void LoadProfiles(string? select)
    {
        ProfileList.Items.Clear();
        foreach (var (key, profile) in Config.Profiles)
        {
            var item = new ProfileItem(key, profile);
            ProfileList.Items.Add(item);
            if (key == select) ProfileList.SelectedItem = item;
        }
        if (ProfileList.SelectedItem is null && ProfileList.Items.Count > 0) ProfileList.SelectedIndex = 0;
        ShowProfile();
    }

    void ProfileList_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowProfile();

    void ShowProfile()
    {
        _loading = true;
        var p = Selected?.Profile;
        ProfilePanel.IsEnabled = p != null;
        ProfileName.Text = p?.DisplayName ?? "";
        HardDiskPath.Text = p?.HardDisk ?? "";
        FloppyList.Items.Clear();
        foreach (string f in p?.Floppies ?? []) FloppyList.Items.Add(f);
        BootFloppyBox.IsChecked = p?.BootFromFloppy == true;
        _loading = false;
        UpdateHardDiskInfo();
    }

    /// <summary>Debajo de la ruta: el tamaño de la imagen, o un aviso si no existe.</summary>
    void UpdateHardDiskInfo()
    {
        string path = HardDiskPath.Text.Trim();
        HardDiskInfo.Text = path.Length == 0 ? T("Sin disco duro: arranca desde el primer disquete de la lista.")
            : File.Exists(path) ? T($"Imagen de {new FileInfo(path).Length / (1024.0 * 1024):N1} MB")
            : T("⚠ No existe ese fichero.");
    }

    void ProfileName_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || Selected is not { } item) return;
        item.Profile.DisplayName = ProfileName.Text;
        ProfileList.Items.Refresh();
    }

    void HardDiskPath_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || Selected is not { } item) return;
        item.Profile.HardDisk = string.IsNullOrWhiteSpace(HardDiskPath.Text) ? null : HardDiskPath.Text.Trim();
        UpdateHardDiskInfo();
    }

    void BootFloppyBox_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { } item) item.Profile.BootFromFloppy = BootFloppyBox.IsChecked == true;
    }

    void SyncFloppies()
    {
        if (Selected is { } item) item.Profile.Floppies = FloppyList.Items.Cast<string>().ToList();
    }

    void NewProfile_Click(object sender, RoutedEventArgs e) => AddVersion();

    /// <summary>
    /// Añade una versión a partir de una imagen: de disco duro (arranca de C:) o de disquete (se añade a A: y arranca
    /// de ella, para instalar). El nombre se toma del fichero y se puede cambiar después.
    /// </summary>
    void AddVersion()
    {
        var dialog = new OpenFileDialog
        {
            Title = T("Imagen de la nueva versión (disco duro, o disquetes de arranque o instalación)"),
            Multiselect = true,
            Filter = T("Imágenes de disco (*.img;*.ima;*.hdd;*.vfd)|*.img;*.ima;*.hdd;*.vfd|Todos (*.*)|*.*"),
        };
        if (Selected?.Profile.HardDisk is { } current && Path.GetDirectoryName(current) is { } dir && Directory.Exists(dir))
            dialog.InitialDirectory = dir;
        if (dialog.ShowDialog(this) != true) return;

        var files = dialog.FileNames.Order(StringComparer.OrdinalIgnoreCase).ToList();
        var floppies = files.Where(f => Array.IndexOf(FloppySetImporter.FloppySizes, new FileInfo(f).Length) >= 0).ToList();
        string? hardDisk = files.Except(floppies).FirstOrDefault();
        var profile = new DosProfile
        {
            DisplayName = Path.GetFileNameWithoutExtension(hardDisk ?? floppies[0]),
            HardDisk = hardDisk,
            Floppies = floppies,
            // Con disquetes, se arranca de ellos (instalación); si C: ya arranca, la sesión no los mete y desmarca esto
            BootFromFloppy = floppies.Count > 0,
        };
        string key = UniqueKey(Slug(profile.DisplayName));
        Config.Profiles[key] = profile;
        LoadProfiles(key);
        ProfileName.Focus();
        ProfileName.SelectAll();
    }

    /// <summary>Clave interna (en config.json) a partir del nombre: letras, cifras, punto y guion.</summary>
    static string Slug(string name)
    {
        string slug = new string(name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' ? c : '-').ToArray()).Trim('-');
        return slug.Length == 0 ? "version" : slug;
    }

    void DuplicateProfile_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } item) return;
        string key = UniqueKey(item.Key);
        Config.Profiles[key] = new DosProfile
        {
            DisplayName = item.Profile.DisplayName + T(" (copia)"),
            HardDisk = item.Profile.HardDisk,
            Floppies = [.. item.Profile.Floppies],
            BootFromFloppy = item.Profile.BootFromFloppy,
        };
        LoadProfiles(key);
    }

    void DeleteProfile_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } item) return;
        if (Config.Profiles.Count <= 1)
        {
            MessageDialog.Show(this, T("Tiene que quedar al menos una versión."), T("Versiones"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (MessageDialog.Show(this, T($"¿Eliminar la versión «{item}»? Las imágenes de disco no se borran."), T("Versiones"),
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        Config.Profiles.Remove(item.Key);
        if (Config.ActiveProfile == item.Key) Config.ActiveProfile = Config.Profiles.Keys.First();
        LoadProfiles(Config.ActiveProfile);
    }

    string UniqueKey(string baseKey)
    {
        string key = baseKey;
        for (int n = 2; Config.Profiles.ContainsKey(key); n++) key = $"{baseKey}-{n}";
        return key;
    }

    void BrowseDisk_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = T("Imagen de disco duro"),
            Filter = T("Imágenes de disco (*.img;*.ima;*.hdd)|*.img;*.ima;*.hdd|Todos (*.*)|*.*"),
        };
        if (File.Exists(HardDiskPath.Text)) dialog.InitialDirectory = Path.GetDirectoryName(HardDiskPath.Text);
        if (dialog.ShowDialog(this) == true) HardDiskPath.Text = dialog.FileName;
    }

    void NewDisk_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new NewDiskDialog(_disksDir) { Owner = this };
        if (dialog.ShowDialog() == true) HardDiskPath.Text = dialog.CreatedPath;
    }

    void AddFloppy_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = T("Imágenes de disquete"),
            Multiselect = true,
            Filter = T("Imágenes de disquete (*.img;*.ima;*.vfd)|*.img;*.ima;*.vfd|Todos (*.*)|*.*"),
        };
        if (dialog.ShowDialog(this) != true) return;
        foreach (string f in dialog.FileNames.Order(StringComparer.OrdinalIgnoreCase)) FloppyList.Items.Add(f);
        SyncFloppies();
    }

    void RemoveFloppy_Click(object sender, RoutedEventArgs e)
    {
        if (FloppyList.SelectedItem is { } f) FloppyList.Items.Remove(f);
        SyncFloppies();
    }

    void MoveFloppyUp_Click(object sender, RoutedEventArgs e)
    {
        int i = FloppyList.SelectedIndex;
        if (i <= 0) return;
        var f = FloppyList.Items[i];
        FloppyList.Items.RemoveAt(i);
        FloppyList.Items.Insert(i - 1, f);
        FloppyList.SelectedIndex = i - 1;
        SyncFloppies();
    }

    #endregion

    void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(SpeedText.Text, out int speed) || speed < 100)
        {
            ErrorText.Text = T("La velocidad debe ser un número de al menos 100.");
            return;
        }
        Config.Machine.Cpu = (CpuModel)((ComboBoxItem)CpuBox.SelectedItem).Tag;
        Config.Machine.MemoryMB = (int)((ComboBoxItem)MemoryBox.SelectedItem).Tag;
        Config.Machine.CyclesPerMs = speed;
        Config.Machine.Use4Dos = FourDosBox.IsChecked == true;
        Config.WriteMode = ModeWriteThrough.IsChecked == true ? DiskWriteMode.WriteThrough
            : ModeDiscard.IsChecked == true ? DiskWriteMode.Discard
            : DiskWriteMode.Overlay;
        Config.Language = (UiLanguage)((ComboBoxItem)LanguageBox.SelectedItem).Tag;
        if (Selected is { } item) Config.ActiveProfile = item.Key;

        var problems = ConfigStore.Validate(Config);
        if (problems.Count > 0 && MessageDialog.Show(this,
                T("Hay problemas en la configuración:\n\n• ") + string.Join("\n• ", problems) + T("\n\n¿Guardar de todos modos?"),
                T("Configuración"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        DialogResult = true;
    }
}
