using System.IO;
using System.Windows;
using System.Windows.Controls;
using Emu.Config;
using Emu.Storage;
using Microsoft.Win32;

namespace Emu.App.Dialogs;

/// <summary>
/// Crea una imagen de disco duro vacía. En modo instalación además se elige de qué perfil se toman
/// los disquetes de instalación.
/// </summary>
public partial class NewDiskDialog : Window
{
    readonly string _disksDir;

    public NewDiskDialog(string disksDir, IEnumerable<KeyValuePair<string, DosProfile>>? installSources = null)
    {
        InitializeComponent();
        _disksDir = disksDir;
        foreach (int mb in DiskMaintenance.CommonSizesMb)
            SizeBox.Items.Add(new ComboBoxItem { Content = $"{mb} MB", Tag = mb, IsSelected = mb == 120 });

        var sources = installSources?.Where(p => p.Value.Floppies.Count > 0).ToList();
        if (sources is { Count: > 0 })
        {
            Title = T("Instalar MS-DOS en un disco nuevo");
            HeaderText.Text = T("Instalar MS-DOS en un disco duro nuevo");
            OkButton.Content = T("Crear e instalar");
            SourcePanel.Visibility = Visibility.Visible;
            foreach (var (key, profile) in sources)
                SourceBox.Items.Add(new ComboBoxItem { Content = T($"{profile.DisplayName}  ({profile.Floppies.Count} disquetes)"), Tag = key });
            SourceBox.SelectedIndex = 0;
            InfoText.Text = T("Se crea el disco vacío y una versión nueva que arranca desde el disco 1 de instalación. " +
                            "Cuando el programa de instalación pida otro disco, cámbialo en el menú Unidades → A: disquete.");
        }
        SourceBox.SelectionChanged += (_, _) => SuggestPath();
        SuggestPath();
    }

    /// <summary>Ruta de la imagen creada.</summary>
    public string CreatedPath { get; private set; } = "";

    /// <summary>Perfil cuyos disquetes se usarán para instalar (modo instalación).</summary>
    public string? SourceProfile => (SourceBox.SelectedItem as ComboBoxItem)?.Tag as string;

    void SuggestPath()
    {
        string name = SourceProfile is { } key ? $"msdos-{key.Replace('.', '-')}" : "disco";
        string path = Path.Combine(_disksDir, name + ".img");
        for (int n = 2; File.Exists(path); n++) path = Path.Combine(_disksDir, $"{name}-{n}.img");
        PathBox.Text = path;
    }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = T("Nueva imagen de disco duro"),
            Filter = T("Imágenes de disco (*.img)|*.img"),
            FileName = Path.GetFileName(PathBox.Text),
            InitialDirectory = Path.GetDirectoryName(PathBox.Text),
            OverwritePrompt = false,
        };
        if (dialog.ShowDialog(this) == true) PathBox.Text = dialog.FileName;
    }

    void Ok_Click(object sender, RoutedEventArgs e)
    {
        string path = PathBox.Text.Trim();
        try
        {
            if (File.Exists(path)) throw new IOException(T("Ya existe un fichero con ese nombre."));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            DiskMaintenance.CreateBlankHardDisk(path, (int)((ComboBoxItem)SizeBox.SelectedItem).Tag);
            CreatedPath = path;
            DialogResult = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ErrorText.Text = ex.Message;
            ErrorText.Visibility = Visibility.Visible;
        }
    }
}
