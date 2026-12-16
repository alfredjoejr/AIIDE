using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AIIDE.Workspace;

public interface IMemoryToolHandler
{
    Task<string> ExecuteMemoryToolAsync(AiToolCall call, CancellationToken cancellationToken);
}

public sealed class WorkspaceTools
{
    private const int MaxTextFileBytes = 80_000;
    private const int MaxIndexedFileBytes = 1_048_576;
    private const int MaxRangedFileBytes = 2_097_152;
    private const int MaxLineRangeWindow = 400;
    private const int MaxProposedFileBytes = 512_000;
    private const int MaxSearchFiles = 1000;
    private const int MaxSearchResults = 40;
    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", "bin", "obj", "node_modules", "packages"
    };
    private static readonly string[] SymbolKeywords =
    [
        "class ", "record ", "interface ", "struct ", "enum ",
        "function ", "def ", "const ", "export ", "fn ",
        "public ", "private ", "internal ", "protected ", "async "
    ];

    private readonly string _rootPath;
    private IMemoryToolHandler? _memoryToolHandler;
    private List<IndexedWorkspaceFile>? _index;
    private bool _indexTruncated;
    private readonly List<PendingFileEdit> _autoAppliedEdits = [];

    public WorkspaceTools(string rootPath, IMemoryToolHandler? memoryToolHandler = null)
    {
        _rootPath = NormalizeRootPath(rootPath);
        _memoryToolHandler = memoryToolHandler;
    }

    public PendingFileEdit? PendingEdit { get; private set; }
    public bool AutoApplyEdits { get; set; }
    public IReadOnlySet<string>? DirtyOpenFilePaths { get; set; }

    public IReadOnlyList<PendingFileEdit> DrainAutoAppliedEdits()
    {
        if (_autoAppliedEdits.Count == 0)
        {
            return [];
        }
        var copy = _autoAppliedEdits.ToArray();
        _autoAppliedEdits.Clear();
        return copy;
    }

    public void SetMemoryToolHandler(IMemoryToolHandler? handler)
    {
        _memoryToolHandler = handler;
    }

    public void InvalidateIndex()
    {
        _index = null;
        _indexTruncated = false;
    }

    public void RestorePendingEdit(PendingFileEdit edit)
    {
        if (PendingEdit is not null)
        {
            throw new InvalidOperationException("A file edit is already waiting for review.");
        }

        var target = ResolvePath(edit.RelativePath, allowRoot: false);
        if (!string.Equals(target, edit.FullPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The saved edit path does not match the current workspace.");
        }
        PendingEdit = edit;
    }

    public async Task<string> ExecuteAsync(AiToolCall call, CancellationToken cancellationToken)
    {
        using var arguments = JsonDocument.Parse(call.Arguments);
        var root = arguments.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("Tool arguments must be a JSON object.");
        }

        return call.Name switch
        {
            "list_workspace_files" => ListFiles(GetOptionalString(root, "directory")),
            "read_workspace_file" => await ReadFileAsync(
                GetRequiredString(root, "path"),
                GetOptionalInt(root, "start_line"),
                GetOptionalInt(root, "end_line"),
                cancellationToken),
            "search_workspace" => await SearchAsync(
                GetRequiredString(root, "query"),
                GetOptionalString(root, "directory"),
                cancellationToken),
            "propose_file_edit" => await ProposeEditAsync(
                GetRequiredString(root, "path"),
                GetRequiredStringAllowEmpty(root, "content"),
                GetRequiredString(root, "summary"),
                cancellationToken),
            "delete_workspace_file" => await DeletePathAsync(
                GetRequiredString(root, "path"),
                GetRequiredString(root, "summary"),
                GetOptionalBool(root, "recursive") ?? false,
                cancellationToken),
            "save_semantic_memory" or
            "search_memory" or
            "record_episodic_memory" or
            "save_task_checkpoint" => _memoryToolHandler is not null
                ? await _memoryToolHandler.ExecuteMemoryToolAsync(call, cancellationToken)
                : throw new InvalidOperationException($"Memory handler is not configured for '{call.Name}'."),
            _ => throw new InvalidOperationException($"Unknown workspace tool '{call.Name}'.")
        };
    }

    public async Task ApplyPendingEditAsync(PendingFileEdit edit, CancellationToken cancellationToken)
    {
        if (PendingEdit != edit)
        {
            throw new InvalidOperationException("This edit is no longer the active proposal.");
        }

        await WriteEditToDiskAsync(edit, cancellationToken);
        PendingEdit = null;
        InvalidateIndex();
    }

    private async Task WriteEditToDiskAsync(PendingFileEdit edit, CancellationToken cancellationToken)
    {
        var target = ResolvePath(edit.RelativePath, allowRoot: false);
        if (edit.IsDelete)
        {
            if (edit.IsDirectory)
            {
                if (!Directory.Exists(target))
                {
                    throw new DirectoryNotFoundException($"Directory '{edit.RelativePath}' no longer exists.");
                }
                ValidateDirectorySafeToDelete(target, edit.RelativePath, allowNonEmpty: true);
                Directory.Delete(target, recursive: true);
                return;
            }

            if (!File.Exists(target))
            {
                throw new FileNotFoundException($"File '{edit.RelativePath}' no longer exists.");
            }
            if (edit.OriginalSha256 is not null)
            {
                var currentBytes = await File.ReadAllBytesAsync(target, cancellationToken);
                EnsureOriginalUnchanged(edit, currentBytes);
            }
            File.Delete(target);
            return;
        }

        var newBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(edit.NewContent);
        if (newBytes.Length > MaxProposedFileBytes)
        {
            throw new InvalidOperationException("The proposed file exceeds the 512 KB limit.");
        }

        if (edit.OriginalSha256 is null)
        {
            if (File.Exists(target) || Directory.Exists(target))
            {
                throw new IOException("The new file path now exists. Review the workspace and ask the assistant to propose again.");
            }

            var parentDir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            await using var newFile = new FileStream(
                target,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true);
            await newFile.WriteAsync(newBytes, cancellationToken);
        }
        else
        {
            if (!File.Exists(target))
            {
                throw new IOException("The original file was removed after the proposal was created.");
            }

            var currentBytes = await File.ReadAllBytesAsync(target, cancellationToken);
            EnsureOriginalUnchanged(edit, currentBytes);

            var temporaryPath = $"{target}.{Guid.NewGuid():N}.aiide.tmp";
            try
            {
                await File.WriteAllBytesAsync(temporaryPath, newBytes, cancellationToken);
                var latestBytes = await File.ReadAllBytesAsync(target, cancellationToken);
                EnsureOriginalUnchanged(edit, latestBytes);
                File.Move(temporaryPath, target, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
        }
    }

    public void DiscardPendingEdit(PendingFileEdit edit)
    {
        if (PendingEdit == edit)
        {
            PendingEdit = null;
        }
    }

    private string ListFiles(string? relativeDirectory)
    {
        var directory = ResolvePath(relativeDirectory ?? string.Empty, allowRoot: true);
        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException($"Directory '{relativeDirectory}' does not exist in the workspace.");
        }

        var entries = Directory.EnumerateFileSystemEntries(directory)
            .Where(path => !IsExcludedDirectory(path))
            .Where(path => !IsSensitiveFile(path))
            .OrderBy(path => Directory.Exists(path) ? 0 : 1)
            .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Take(300)
            .Select(path => new
            {
                path = Path.GetRelativePath(_rootPath, path).Replace('\\', '/'),
                type = Directory.Exists(path) ? "directory" : "file"
            })
            .ToArray();
        return JsonSerializer.Serialize(new { directory = relativeDirectory ?? ".", entries, truncated = entries.Length == 300 });
    }

    private async Task<string> ReadFileAsync(
        string relativePath,
        int? startLine,
        int? endLine,
        CancellationToken cancellationToken)
    {
        var path = ResolvePath(relativePath, allowRoot: false);
        if (IsSensitiveFile(path))
        {
            throw new InvalidOperationException("Workspace tools do not read credential or private-key files.");
        }
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Workspace file '{relativePath}' does not exist.");
        }

        var info = new FileInfo(path);
        var hasRange = startLine.HasValue || endLine.HasValue;
        if (!hasRange && info.Length <= MaxTextFileBytes)
        {
            var content = await ReadTextFileAsync(path, MaxTextFileBytes, cancellationToken);
            var totalLines = CountLines(content);
            return JsonSerializer.Serialize(new
            {
                path = relativePath,
                totalLines,
                content
            });
        }

        var fullContent = await ReadTextFileAsync(path, MaxRangedFileBytes, cancellationToken);
        var lines = fullContent.Split('\n');
        var total = lines.Length;
        var start = Math.Clamp(startLine ?? 1, 1, Math.Max(1, total));
        var requestedEnd = endLine ?? Math.Min(total, start + MaxLineRangeWindow - 1);
        var clampedEnd = Math.Clamp(requestedEnd, start, Math.Min(total, start + MaxLineRangeWindow - 1));

        var builder = new StringBuilder();
        var truncatedBySize = false;
        var actualEnd = start - 1;
        for (var i = start - 1; i < clampedEnd; i++)
        {
            var lineText = lines[i].TrimEnd('\r');
            var formatted = $"{i + 1}: {lineText}\n";
            if (builder.Length + formatted.Length > MaxTextFileBytes)
            {
                truncatedBySize = true;
                break;
            }
            builder.Append(formatted);
            actualEnd = i + 1;
        }

        var resolvedEnd = Math.Max(start, actualEnd);
        var isTruncated = truncatedBySize ||
                          (!hasRange && total > resolvedEnd) ||
                          (endLine.HasValue && endLine.Value > clampedEnd);
        var note = !hasRange
            ? $"Large file ({total} lines); showing lines {start}-{resolvedEnd}. Pass start_line and end_line to read subsequent sections."
            : null;

        return JsonSerializer.Serialize(new
        {
            path = relativePath,
            startLine = start,
            endLine = resolvedEnd,
            totalLines = total,
            truncated = isTruncated,
            note,
            content = builder.ToString().TrimEnd('\n')
        });
    }

    private async Task<string> SearchAsync(
        string query,
        string? relativeDirectory,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new InvalidOperationException("Search query cannot be empty.");
        }

        var startDirectory = ResolvePath(relativeDirectory ?? string.Empty, allowRoot: true);
        if (!Directory.Exists(startDirectory))
        {
            throw new DirectoryNotFoundException($"Directory '{relativeDirectory}' does not exist in the workspace.");
        }

        await EnsureIndexAsync(cancellationToken);

        var scopePrefix = string.Equals(startDirectory, _rootPath, StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : Path.GetRelativePath(_rootPath, startDirectory).Replace('\\', '/').TrimEnd('/') + "/";

        var tokens = TokenizeQuery(query);
        var candidates = new List<SearchMatch>();

        foreach (var file in _index!)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (scopePrefix.Length > 0 &&
                !file.RelativePath.StartsWith(scopePrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var pathBoost = tokens.Count(token =>
                file.RelativePath.Contains(token, StringComparison.OrdinalIgnoreCase)) * 15;

            for (var index = 0; index < file.Lines.Length; index++)
            {
                var line = file.Lines[index];
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                var exactPhrase = line.Contains(query, StringComparison.OrdinalIgnoreCase);
                var tokenHits = 0;
                if (!exactPhrase && tokens.Length > 0)
                {
                    foreach (var token in tokens)
                    {
                        if (line.Contains(token, StringComparison.OrdinalIgnoreCase))
                        {
                            tokenHits++;
                        }
                    }
                }

                if (!exactPhrase && tokenHits == 0)
                {
                    continue;
                }

                var isSymbol = LooksLikeSymbolDefinition(line);
                var score = (exactPhrase ? 100 : 0) +
                            (tokens.Length > 0 && tokenHits == tokens.Length ? 40 : tokenHits * 10) +
                            (isSymbol ? 35 : 0) +
                            pathBoost;

                candidates.Add(new SearchMatch(
                    file.RelativePath,
                    index + 1,
                    line.Length > 500 ? line[..500] : line,
                    score,
                    isSymbol));
            }
        }

        var ordered = candidates
            .OrderByDescending(match => match.Score)
            .ThenBy(match => match.Path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(match => match.Line)
            .Take(MaxSearchResults)
            .Select(match => new
            {
                path = match.Path,
                line = match.Line,
                text = match.Text,
                score = match.Score,
                isSymbol = match.IsSymbol
            })
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            query,
            results = ordered,
            filesInspected = _index.Count,
            truncated = _indexTruncated || candidates.Count > MaxSearchResults
        });
    }

    private async Task EnsureIndexAsync(CancellationToken cancellationToken)
    {
        if (_index is not null)
        {
            return;
        }

        var indexed = new List<IndexedWorkspaceFile>();
        var directories = new Queue<string>();
        directories.Enqueue(_rootPath);
        var truncated = false;

        while (directories.Count > 0 && indexed.Count < MaxSearchFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = directories.Dequeue();

            foreach (var childDirectory in Directory.EnumerateDirectories(directory))
            {
                if (!IsExcludedDirectory(childDirectory))
                {
                    RejectReparsePoint(childDirectory);
                    directories.Enqueue(childDirectory);
                }
            }

            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if (indexed.Count >= MaxSearchFiles)
                {
                    truncated = true;
                    break;
                }

                RejectReparsePoint(file);
                if (IsSensitiveFile(file))
                {
                    continue;
                }
                var relativePath = Path.GetRelativePath(_rootPath, file).Replace('\\', '/');
                if (relativePath.Contains("WebAssets/vs/", StringComparison.OrdinalIgnoreCase) ||
                    relativePath.Contains("WebAssets/xterm/", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".min.js", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".min.css", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".map", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (new FileInfo(file).Length > MaxIndexedFileBytes)
                {
                    continue;
                }

                try
                {
                    var content = await ReadTextFileAsync(file, MaxIndexedFileBytes, cancellationToken);
                    var lines = content.Split('\n');
                    for (var i = 0; i < lines.Length; i++)
                    {
                        lines[i] = lines[i].TrimEnd('\r');
                    }

                    indexed.Add(new IndexedWorkspaceFile(
                        relativePath,
                        lines));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Skip binary or non-UTF8 files during indexing.
                }
            }
        }

        if (directories.Count > 0)
        {
            truncated = true;
        }

        _index = indexed;
        _indexTruncated = truncated;
    }

    private static string[] TokenizeQuery(string query)
    {
        return query
            .Split([' ', '\t', '\r', '\n', '.', ':', '/', '\\', '(', ')', ',', ';'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(token => token.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToArray();
    }

    private static bool LooksLikeSymbolDefinition(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.Length == 0 || trimmed.StartsWith("//") || trimmed.StartsWith('#'))
        {
            return false;
        }

        foreach (var keyword in SymbolKeywords)
        {
            if (trimmed.Contains(keyword, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static int CountLines(string content)
    {
        if (content.Length == 0)
        {
            return 0;
        }
        var count = 1;
        foreach (var ch in content)
        {
            if (ch == '\n')
            {
                count++;
            }
        }
        return count;
    }

    private async Task<string> ProposeEditAsync(
        string relativePath,
        string newContent,
        string summary,
        CancellationToken cancellationToken)
    {
        if (PendingEdit is not null)
        {
            throw new InvalidOperationException("A file edit is already waiting for user review.");
        }
        if (Encoding.UTF8.GetByteCount(newContent) > MaxProposedFileBytes)
        {
            throw new InvalidOperationException("The proposed file exceeds the 512 KB limit.");
        }

        var path = ResolvePath(relativePath, allowRoot: false);
        if (IsSensitiveFile(path))
        {
            throw new InvalidOperationException("Workspace tools do not propose edits to credential or private-key files.");
        }
        var exists = File.Exists(path);
        if (Directory.Exists(path))
        {
            throw new InvalidOperationException("The proposal target is a directory, not a file.");
        }

        string? originalContent = null;
        string? originalHash = null;
        if (exists)
        {
            var originalBytes = await File.ReadAllBytesAsync(path, cancellationToken);
            if (originalBytes.Length > MaxProposedFileBytes)
            {
                throw new InvalidOperationException("The existing file exceeds the 512 KB edit limit.");
            }
            originalContent = DecodeTextFile(originalBytes);
            originalHash = Convert.ToHexString(SHA256.HashData(originalBytes));
        }

        var relative = Path.GetRelativePath(_rootPath, path).Replace('\\', '/');
        var edit = new PendingFileEdit(
            relative,
            path,
            summary,
            originalContent,
            originalHash,
            newContent);

        var isDirtyInEditor = DirtyOpenFilePaths?.Contains(path) == true;
        if (AutoApplyEdits && !isDirtyInEditor)
        {
            await WriteEditToDiskAsync(edit, cancellationToken);
            InvalidateIndex();
            _autoAppliedEdits.Add(edit);
            return JsonSerializer.Serialize(new
            {
                status = "applied",
                path = relative,
                summary,
                message = "Auto (Turbo) mode: change applied directly to disk."
            });
        }

        PendingEdit = edit;
        return JsonSerializer.Serialize(new
        {
            status = "pending_review",
            path = relative,
            summary,
            message = isDirtyInEditor
                ? "The file has unsaved editor changes, so this edit was staged for manual review."
                : "The change has not been applied. The user must review it in AIIDE."
        });
    }

    private async Task<string> DeletePathAsync(
        string relativePath,
        string summary,
        bool recursive,
        CancellationToken cancellationToken)
    {
        if (PendingEdit is not null)
        {
            throw new InvalidOperationException("A file edit is already waiting for user review.");
        }

        var path = ResolvePath(relativePath, allowRoot: false);
        if (IsSensitiveFile(path))
        {
            throw new InvalidOperationException("Workspace tools do not delete credential or private-key files.");
        }

        var isFile = File.Exists(path);
        var isDir = !isFile && Directory.Exists(path);
        if (!isFile && !isDir)
        {
            throw new FileNotFoundException($"Workspace path '{relativePath}' does not exist.");
        }

        string? originalContent;
        string? originalHash = null;
        if (isDir)
        {
            ValidateDirectorySafeToDelete(path, relativePath, allowNonEmpty: recursive);
            originalContent = $"[Directory: {Path.GetRelativePath(_rootPath, path).Replace('\\', '/')}]";
        }
        else
        {
            var originalBytes = await File.ReadAllBytesAsync(path, cancellationToken);
            originalHash = Convert.ToHexString(SHA256.HashData(originalBytes));
            if (originalBytes.Length <= MaxTextFileBytes)
            {
                try
                {
                    originalContent = DecodeTextFile(originalBytes);
                }
                catch (InvalidOperationException)
                {
                    originalContent = $"[Binary file: {originalBytes.Length:N0} bytes]";
                }
            }
            else
            {
                originalContent = $"[Large file: {originalBytes.Length:N0} bytes]";
            }
        }

        var relative = Path.GetRelativePath(_rootPath, path).Replace('\\', '/');
        var edit = new PendingFileEdit(
            relative,
            path,
            summary,
            originalContent,
            originalHash,
            string.Empty,
            IsDelete: true,
            IsDirectory: isDir);

        var dirPrefix = path + Path.DirectorySeparatorChar;
        var isDirtyInEditor = DirtyOpenFilePaths is not null &&
            (DirtyOpenFilePaths.Contains(path) ||
             (isDir && DirtyOpenFilePaths.Any(d => d.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase))));

        if (AutoApplyEdits && !isDirtyInEditor)
        {
            await WriteEditToDiskAsync(edit, cancellationToken);
            InvalidateIndex();
            _autoAppliedEdits.Add(edit);
            return JsonSerializer.Serialize(new
            {
                status = "deleted",
                path = relative,
                summary,
                message = "Auto (Turbo) mode: deleted directly from disk."
            });
        }

        PendingEdit = edit;
        return JsonSerializer.Serialize(new
        {
            status = "pending_review",
            action = "delete",
            path = relative,
            summary,
            message = isDirtyInEditor
                ? "Target has unsaved editor changes, so deletion was staged for manual review."
                : "Deletion has not been applied yet. The user must review and confirm it in AIIDE."
        });
    }

    private static void ValidateDirectorySafeToDelete(string directoryPath, string relativePath, bool allowNonEmpty)
    {
        RejectReparsePoint(directoryPath);
        if (!allowNonEmpty && Directory.EnumerateFileSystemEntries(directoryPath).Any())
        {
            throw new InvalidOperationException(
                $"Directory '{relativePath}' is not empty. Set recursive=true to delete it and its contents.");
        }

        const int maxEntries = 500;
        var count = 0;
        var queue = new Queue<string>();
        queue.Enqueue(directoryPath);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                count++;
                if (count > maxEntries)
                {
                    throw new InvalidOperationException(
                        $"Directory '{relativePath}' contains more than {maxEntries} items; refusing recursive delete.");
                }
                RejectReparsePoint(entry);
                if (Directory.Exists(entry))
                {
                    if (ExcludedDirectories.Contains(Path.GetFileName(entry)))
                    {
                        throw new InvalidOperationException(
                            "Workspace tools do not delete protected or dependency directories.");
                    }
                    queue.Enqueue(entry);
                }
                else if (IsSensitiveFile(entry))
                {
                    throw new InvalidOperationException(
                        "Workspace tools do not delete credential or private-key files.");
                }
            }
        }
    }

    private string ResolvePath(string relativePath, bool allowRoot)
    {
        if (Path.IsPathRooted(relativePath))
        {
            throw new InvalidOperationException("Workspace tools accept relative paths only.");
        }

        var fullPath = Path.GetFullPath(Path.Combine(_rootPath, relativePath));
        var prefix = _rootPath.EndsWith(Path.DirectorySeparatorChar) ||
                     _rootPath.EndsWith(Path.AltDirectorySeparatorChar)
            ? _rootPath
            : _rootPath + Path.DirectorySeparatorChar;
        if (!string.Equals(fullPath, _rootPath, StringComparison.OrdinalIgnoreCase) &&
            !fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The requested path is outside the open workspace.");
        }
        if (!allowRoot && string.Equals(fullPath, _rootPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("A file path is required.");
        }

        RejectReparsePointsInPath(fullPath);
        return fullPath;
    }

    private static string NormalizeRootPath(string rootPath)
    {
        var fullPath = Path.GetFullPath(rootPath);
        var volumeRoot = Path.GetPathRoot(fullPath);
        return string.Equals(fullPath, volumeRoot, StringComparison.OrdinalIgnoreCase)
            ? fullPath
            : fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private void RejectReparsePointsInPath(string fullPath)
    {
        var relative = Path.GetRelativePath(_rootPath, fullPath);
        var current = _rootPath;
        if (relative == ".")
        {
            return;
        }

        foreach (var segment in relative.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (ExcludedDirectories.Contains(segment))
            {
                throw new InvalidOperationException("Workspace tools do not access generated or dependency directories.");
            }
            current = Path.Combine(current, segment);
            if (File.Exists(current) || Directory.Exists(current))
            {
                RejectReparsePoint(current);
            }
        }
    }

    private static void RejectReparsePoint(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("Workspace tools do not follow symbolic links or reparse points.");
        }
    }

    private static bool IsExcludedDirectory(string path)
    {
        return Directory.Exists(path) && ExcludedDirectories.Contains(Path.GetFileName(path));
    }

    private static bool IsSensitiveFile(string path)
    {
        var name = Path.GetFileName(path);
        if (name.Equals(".env.example", StringComparison.OrdinalIgnoreCase) ||
            name.Equals(".env.sample", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var extension = Path.GetExtension(name);
        return name.Equals(".env", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase) ||
               name.Equals(".npmrc", StringComparison.OrdinalIgnoreCase) ||
               name.Equals(".netrc", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("id_rsa", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("id_ed25519", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".key", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".pem", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".pfx", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".p12", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".p8", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> ReadTextFileAsync(
        string path,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (info.Length > maxBytes)
        {
            throw new InvalidOperationException(
                $"File '{Path.GetFileName(path)}' exceeds the {maxBytes / 1024} KB read limit.");
        }

        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        return DecodeTextFile(bytes);
    }

    private static string DecodeTextFile(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(
                encoderShouldEmitUTF8Identifier: false,
                throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidOperationException("Workspace tools only read UTF-8 text files.", exception);
        }
    }

    private static string GetRequiredString(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var property) ||
            property.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(property.GetString()))
        {
            throw new InvalidOperationException($"Tool argument '{propertyName}' is required.");
        }
        return property.GetString()!;
    }

    private static string GetRequiredStringAllowEmpty(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var property) ||
            property.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException($"Tool argument '{propertyName}' is required.");
        }
        return property.GetString() ?? string.Empty;
    }

    private static string? GetOptionalString(JsonElement root, string propertyName)
    {
        return root.TryGetProperty(propertyName, out var property) &&
               property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    private static bool? GetOptionalBool(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var property))
        {
            return null;
        }
        return property.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static int? GetOptionalInt(JsonElement root, string propertyName)
    {
        if (root.TryGetProperty(propertyName, out var property) &&
            property.ValueKind == JsonValueKind.Number &&
            property.TryGetInt32(out var value))
        {
            return value;
        }
        return null;
    }

    private static void EnsureOriginalUnchanged(PendingFileEdit edit, byte[] currentBytes)
    {
        var currentHash = Convert.ToHexString(SHA256.HashData(currentBytes));
        if (!string.Equals(currentHash, edit.OriginalSha256, StringComparison.Ordinal))
        {
            throw new IOException(
                $"'{edit.RelativePath}' changed after the proposal was created. No changes were applied.");
        }
    }

    public static bool TryValidateInlineRelativePath(
        string rawInput,
        string targetDir,
        string workspaceRoot,
        bool isDirectory,
        out string resolvedFullPath,
        out string error)
    {
        resolvedFullPath = string.Empty;
        var trimmed = rawInput.Trim().Replace('/', Path.DirectorySeparatorChar);
        trimmed = trimmed.TrimEnd(Path.DirectorySeparatorChar);

        if (string.IsNullOrWhiteSpace(trimmed))
        {
            error = isDirectory ? "Enter a folder name." : "Enter a file name.";
            return false;
        }

        if (Path.IsPathRooted(trimmed))
        {
            error = "Use a relative name or path (not a rooted path).";
            return false;
        }

        var segments = trimmed.Split(Path.DirectorySeparatorChar, StringSplitOptions.None);
        var invalidChars = Path.GetInvalidFileNameChars();
        foreach (var segment in segments)
        {
            if (string.IsNullOrWhiteSpace(segment) ||
                segment is "." or ".." ||
                segment.IndexOfAny(invalidChars) >= 0 ||
                segment.EndsWith(' ') ||
                segment.EndsWith('.'))
            {
                error = "Invalid file or folder name segment.";
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(targetDir))
        {
            error = "Open a folder first.";
            return false;
        }

        var rootFull = Path.GetFullPath(workspaceRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootPrefix = rootFull + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(targetDir, trimmed));
        if (!candidate.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            error = "Path must stay inside the open workspace.";
            return false;
        }

        if (File.Exists(candidate) || Directory.Exists(candidate))
        {
            error = "A file or folder with that name already exists.";
            return false;
        }

        resolvedFullPath = candidate;
        error = string.Empty;
        return true;
    }

    private sealed record IndexedWorkspaceFile(string RelativePath, string[] Lines);

    private sealed record SearchMatch(string Path, int Line, string Text, int Score, bool IsSymbol);
}
