using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace Emu.App.Dialogs;

/// <summary>Elige una carpeta, una letra libre (D-Z) y si es de solo lectura.</summary>
public partial class MountDialog : Window
{
    public MountDialog(IEnumerable<char> usedLetters)
    {
        InitializeComponent();
        var used = usedLetters.Select(char.ToUpperInvariant).ToHashSet();
        var free = Enumerable.Range('D', 23).Select(c => (char)c).Where(c => !used.Contains(c)).ToList();
        foreach (char c in free) LetterBox.Items.Add($"{c}:");
        // Por defecto P: si está libre (como en la configuración de ejemplo), si no la primera libre
        LetterBox.SelectedIndex = free.Contains('P') ? free.IndexOf('P') : 0;
    }

    public char Letter => ((string)LetterBox.SelectedItem)[0];
    public string FolderPath => PathBox.Text.Trim();
    public bool IsReadOnly => ReadOnlyBox.IsChecked == true;

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = T("Carpeta para la unidad de DOS") };
        if (Directory.Exists(FolderPath)) dialog.InitialDirectory = FolderPath;
        if (dialog.ShowDialog(this) == true) PathBox.Text = dialog.FolderName;
    }

    void BrowseArchive_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = T("Archivo comprimido para la unidad de DOS"),
            Filter = T("Archivos comprimidos (*.zip;*.7z;*.rar)|*.zip;*.7z;*.rar|Todos (*.*)|*.*"),
        };
        if (Path.GetDirectoryName(FolderPath) is { Length: > 0 } dir && Directory.Exists(dir)) dialog.InitialDirectory = dir;
        if (dialog.ShowDialog(this) == true) PathBox.Text = dialog.FileName;
    }

    /// <summary>La ruta es un archivo comprimido (no una carpeta).</summary>
    public bool IsArchive => File.Exists(FolderPath) && Emu.Storage.ArchiveDrive.IsArchive(FolderPath);

    void Ok_Click(object sender, RoutedEventArgs e)
    {
        string? error = LetterBox.SelectedItem is null ? T("No quedan letras libres.")
            : !Directory.Exists(FolderPath) && !IsArchive ? T("No existe la carpeta o el archivo comprimido (.zip, .7z, .rar).")
            : null;
        if (error != null)
        {
            ErrorText.Text = error;
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        DialogResult = true;
    }
}
