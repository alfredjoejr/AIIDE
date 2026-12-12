using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace AIIDE.Workspace;

public sealed record FileLanguage(string Name, string MonacoLanguage, string Badge, Brush IconBrush);

public static class FileLanguageCatalog
{
    private static FileLanguage Create(string name, string language, string badge, byte red, byte green, byte blue) =>
        new(name, language, badge, new SolidColorBrush(Color.FromArgb(255, red, green, blue)));

    public static FileLanguage PlainText { get; } =
        Create("Plain Text", "plaintext", "TXT", 160, 160, 160);

    public static FileLanguage Folder { get; } =
        Create("Folder", "plaintext", "", 120, 170, 220);

    private static readonly IReadOnlyDictionary<string, FileLanguage> ByExtension =
        new Dictionary<string, FileLanguage>(StringComparer.OrdinalIgnoreCase)
        {
            [".java"] = Create("Java", "java", "J", 231, 111, 0),
            [".cs"] = Create("C#", "csharp", "C#", 155, 79, 150),
            [".js"] = Create("JavaScript", "javascript", "JS", 247, 223, 30),
            [".mjs"] = Create("JavaScript", "javascript", "JS", 247, 223, 30),
            [".cjs"] = Create("JavaScript", "javascript", "JS", 247, 223, 30),
            [".jsx"] = Create("JavaScript React", "javascript", "JS", 247, 223, 30),
            [".ts"] = Create("TypeScript", "typescript", "TS", 49, 120, 198),
            [".tsx"] = Create("TypeScript React", "typescript", "TS", 49, 120, 198),
            [".py"] = Create("Python", "python", "PY", 55, 118, 171),
            [".pyw"] = Create("Python", "python", "PY", 55, 118, 171),
            [".html"] = Create("HTML", "html", "<>", 227, 79, 38),
            [".htm"] = Create("HTML", "html", "<>", 227, 79, 38),
            [".css"] = Create("CSS", "css", "#", 21, 114, 182),
            [".scss"] = Create("SCSS", "scss", "#", 21, 114, 182),
            [".less"] = Create("Less", "less", "#", 21, 114, 182),
            [".json"] = Create("JSON", "json", "{}", 203, 186, 83),
            [".md"] = Create("Markdown", "markdown", "M", 81, 154, 186),
            [".markdown"] = Create("Markdown", "markdown", "M", 81, 154, 186),
            [".xml"] = Create("XML", "xml", "<>", 0, 96, 172),
            [".xaml"] = Create("XAML", "xml", "<>", 0, 96, 172),
            [".yaml"] = Create("YAML", "yaml", "Y", 203, 23, 30),
            [".yml"] = Create("YAML", "yaml", "Y", 203, 23, 30),
            [".txt"] = PlainText,
            [".go"] = Create("Go", "go", "GO", 0, 173, 216),
            [".rs"] = Create("Rust", "rust", "R", 222, 165, 132),
            [".c"] = Create("C", "cpp", "C", 168, 185, 204),
            [".h"] = Create("C/C++ Header", "cpp", "C++", 101, 154, 210),
            [".cc"] = Create("C++", "cpp", "C++", 101, 154, 210),
            [".cpp"] = Create("C++", "cpp", "C++", 101, 154, 210),
            [".cxx"] = Create("C++", "cpp", "C++", 101, 154, 210),
            [".hpp"] = Create("C++ Header", "cpp", "C++", 101, 154, 210),
            [".sql"] = Create("SQL", "sql", "SQL", 227, 140, 0),
            [".php"] = Create("PHP", "php", "PHP", 119, 123, 180),
            [".rb"] = Create("Ruby", "ruby", "RB", 204, 52, 45),
            [".swift"] = Create("Swift", "swift", "SW", 240, 81, 56),
            [".sh"] = Create("Shell Script", "shell", "$", 137, 224, 81),
            [".bash"] = Create("Shell Script", "shell", "$", 137, 224, 81),
            [".ps1"] = Create("PowerShell", "powershell", "PS", 83, 145, 254),
            [".psm1"] = Create("PowerShell", "powershell", "PS", 83, 145, 254),
            [".psd1"] = Create("PowerShell", "powershell", "PS", 83, 145, 254),
            [".kt"] = Create("Kotlin", "kotlin", "K", 169, 123, 255),
            [".kts"] = Create("Kotlin", "kotlin", "K", 169, 123, 255),
            [".dart"] = Create("Dart", "dart", "D", 1, 117, 194)
        };

    public static FileLanguage Detect(string path)
    {
        var extension = Path.GetExtension(path);
        return ByExtension.TryGetValue(extension, out var language) ? language : PlainText;
    }
}
