using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace AIIDE.Models;

public sealed class ExplorerEntry(string path, string name, bool isDirectory, int depth) : INotifyPropertyChanged
{
    private bool _isExpanded;
    private readonly FileLanguage _language = FileLanguageCatalog.Detect(name);

    public string Path { get; } = path;
    public string Name { get; } = name;
    public bool IsDirectory { get; } = isDirectory;
    public int Depth { get; } = depth;
    public Thickness Indentation => new(8 + Depth * 12, 0, 0, 0);
    public string ChevronGlyph => IsDirectory ? (IsExpanded ? "\uE70D" : "\uE76C") : string.Empty;
    public string FileBadge => IsDirectory ? string.Empty : _language.Badge;
    public string IconBadge => IsDirectory ? (IsExpanded ? "[-]" : "[+]") : _language.Badge;
    public Brush IconBrush => IsDirectory ? FileLanguageCatalog.Folder.IconBrush : _language.IconBrush;

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value)
            {
                return;
            }
            _isExpanded = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IconBadge));
            OnPropertyChanged(nameof(ChevronGlyph));
        }
    }

    public List<ExplorerEntry>? Children { get; set; }
    public string DisplayName => Name;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
