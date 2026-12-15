using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml.Media;

namespace AIIDE.Models;

public sealed class EditorTab(string path, string name, string content) : INotifyPropertyChanged
{
    private readonly FileLanguage _language = FileLanguageCatalog.Detect(name);
    private string _content = content;
    private bool _isDirty;

    public string Path { get; } = path;
    public string Name { get; } = name;
    public string IconBadge => _language.Badge;
    public Brush IconBrush => _language.IconBrush;

    public string Content
    {
        get => _content;
        set
        {
            if (_content == value)
            {
                return;
            }
            _content = value;
            OnPropertyChanged();
        }
    }

    public bool IsDirty
    {
        get => _isDirty;
        set
        {
            if (_isDirty == value)
            {
                return;
            }
            _isDirty = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayTitle));
        }
    }

    public string DisplayTitle => IsDirty ? $"{Name} \u25CF" : Name;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
