using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace AIIDE.Terminal;

public sealed record TerminalProfile(string Id, string DisplayName, string ShortName, string CommandLine)
{
    public static IReadOnlyList<TerminalProfile> DiscoverAvailable()
    {
        var profiles = new List<TerminalProfile>();
        if (ExistsInPath("pwsh.exe"))
        {
            profiles.Add(new TerminalProfile("pwsh", "PowerShell 7 (pwsh)", "pwsh", "pwsh.exe -NoLogo"));
        }

        profiles.Add(new TerminalProfile("powershell", "Windows PowerShell", "powershell", "powershell.exe -NoLogo"));
        profiles.Add(new TerminalProfile("cmd", "Command Prompt (cmd)", "cmd", "cmd.exe"));
        return profiles;
    }

    public static TerminalProfile GetDefault()
    {
        var available = DiscoverAvailable();
        return available[0];
    }

    private static bool ExistsInPath(string executable)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathVar))
        {
            return false;
        }

        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), executable);
                if (File.Exists(candidate))
                {
                    return true;
                }
            }
            catch
            {
                // Skip invalid PATH segments.
            }
        }
        return false;
    }
}

public sealed partial class ConPtyTerminalSession : IDisposable
{
    private const uint PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;
    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const int STARTF_USESTDHANDLES = 0x00000100;
    private const int MaxRollingPlainTextChars = 8000;

    private readonly Lock _writeLock = new();
    private readonly Lock _bufferLock = new();
    private readonly StringBuilder _plainTextBuffer = new();

    private IntPtr _pseudoConsoleHandle;
    private IntPtr _processHandle;
    private IntPtr _threadHandle;
    private FileStream? _inputStream;
    private FileStream? _outputStream;
    private int _disposed;
    private int _hasExited;

    public string Id { get; }
    public string Title { get; }
    public TerminalProfile Profile { get; }
    public string WorkingDirectory { get; }
    public int ProcessId { get; }
    public bool HasExited => Volatile.Read(ref _hasExited) != 0;

    public event Action<string>? OutputReceived;
    public event Action<int>? Exited;

    public ConPtyTerminalSession(
        string id,
        TerminalProfile profile,
        string workingDirectory,
        short initialCols = 120,
        short initialRows = 30)
    {
        Id = id;
        Profile = profile;
        Title = profile.ShortName;
        WorkingDirectory = Directory.Exists(workingDirectory)
            ? workingDirectory
            : Environment.CurrentDirectory;

        var cols = Math.Max((short)2, initialCols);
        var rows = Math.Max((short)2, initialRows);

        if (!CreatePipe(out var inputReadSide, out var inputWriteSide, IntPtr.Zero, 0))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe (input) failed.");
        }
        if (!CreatePipe(out var outputReadSide, out var outputWriteSide, IntPtr.Zero, 0))
        {
            inputReadSide.Dispose();
            inputWriteSide.Dispose();
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe (output) failed.");
        }

        var size = new COORD { X = cols, Y = rows };
        var hr = CreatePseudoConsole(
            size,
            inputReadSide.DangerousGetHandle(),
            outputWriteSide.DangerousGetHandle(),
            0,
            out _pseudoConsoleHandle);
        if (hr != 0)
        {
            inputReadSide.Dispose();
            inputWriteSide.Dispose();
            outputReadSide.Dispose();
            outputWriteSide.Dispose();
            Marshal.ThrowExceptionForHR(hr);
        }

        var lpAttributeList = IntPtr.Zero;
        var attributeListInitialized = false;
        try
        {
            var lpSize = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref lpSize);
            lpAttributeList = Marshal.AllocHGlobal(lpSize);
            if (!InitializeProcThreadAttributeList(lpAttributeList, 1, 0, ref lpSize))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList failed.");
            }
            attributeListInitialized = true;

            if (!UpdateProcThreadAttribute(
                    lpAttributeList,
                    0,
                    (IntPtr)PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                    _pseudoConsoleHandle,
                    (IntPtr)IntPtr.Size,
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "UpdateProcThreadAttribute failed.");
            }

            var startupInfo = new STARTUPINFOEX
            {
                StartupInfo = new STARTUPINFO
                {
                    cb = Marshal.SizeOf<STARTUPINFOEX>(),
                    dwFlags = STARTF_USESTDHANDLES
                },
                lpAttributeList = lpAttributeList
            };

            var commandLine = new StringBuilder(profile.CommandLine);
            if (!CreateProcessW(
                    null,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    EXTENDED_STARTUPINFO_PRESENT,
                    IntPtr.Zero,
                    WorkingDirectory,
                    ref startupInfo,
                    out var processInfo))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Failed to start '{profile.CommandLine}'.");
            }

            _processHandle = processInfo.hProcess;
            _threadHandle = processInfo.hThread;
            ProcessId = processInfo.dwProcessId;
        }
        catch
        {
            if (_pseudoConsoleHandle != IntPtr.Zero)
            {
                ClosePseudoConsole(_pseudoConsoleHandle);
                _pseudoConsoleHandle = IntPtr.Zero;
            }
            inputReadSide.Dispose();
            inputWriteSide.Dispose();
            outputReadSide.Dispose();
            outputWriteSide.Dispose();
            throw;
        }
        finally
        {
            if (attributeListInitialized && lpAttributeList != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(lpAttributeList);
            }
            if (lpAttributeList != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(lpAttributeList);
            }
        }

        // Close ConPTY-owned ends in the parent immediately so child exit produces EOF.
        inputReadSide.Dispose();
        outputWriteSide.Dispose();

        _inputStream = new FileStream(inputWriteSide, FileAccess.Write, 4096, isAsync: false);
        _outputStream = new FileStream(outputReadSide, FileAccess.Read, 4096, isAsync: false);

        Task.Run(ReadOutputLoop);
        Task.Run(WaitForExitLoop);
    }

    public void Write(string text)
    {
        if (Volatile.Read(ref _disposed) != 0 || HasExited || string.IsNullOrEmpty(text))
        {
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        lock (_writeLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _inputStream is null)
            {
                return;
            }

            try
            {
                _inputStream.Write(bytes, 0, bytes.Length);
                _inputStream.Flush();
            }
            catch
            {
                // Ignore write errors if the child process closed concurrently.
            }
        }
    }

    public void Resize(short cols, short rows)
    {
        if (Volatile.Read(ref _disposed) != 0 || _pseudoConsoleHandle == IntPtr.Zero)
        {
            return;
        }

        var clampedCols = Math.Max((short)2, cols);
        var clampedRows = Math.Max((short)2, rows);
        ResizePseudoConsole(_pseudoConsoleHandle, new COORD { X = clampedCols, Y = clampedRows });
    }

    public string GetRecentPlainText(int maxChars = 4000)
    {
        lock (_bufferLock)
        {
            if (_plainTextBuffer.Length == 0)
            {
                return string.Empty;
            }
            var text = _plainTextBuffer.ToString();
            return text.Length > maxChars ? text[^maxChars..] : text;
        }
    }

    private void ReadOutputLoop()
    {
        var buffer = new byte[4096];
        var chars = new char[4096];
        var decoder = Encoding.UTF8.GetDecoder();

        try
        {
            while (Volatile.Read(ref _disposed) == 0 && _outputStream is { } stream)
            {
                var bytesRead = stream.Read(buffer, 0, buffer.Length);
                if (bytesRead <= 0)
                {
                    break;
                }

                var charCount = decoder.GetChars(buffer, 0, bytesRead, chars, 0, flush: false);
                if (charCount > 0)
                {
                    var chunk = new string(chars, 0, charCount);
                    AppendPlainText(chunk);
                    OutputReceived?.Invoke(chunk);
                }
            }
        }
        catch
        {
            // Expected when ConPTY / pipe closes on dispose or exit.
        }
    }

    private void WaitForExitLoop()
    {
        try
        {
            if (_processHandle != IntPtr.Zero)
            {
                WaitForSingleObject(_processHandle, INFINITE);
                GetExitCodeProcess(_processHandle, out var exitCode);
                Volatile.Write(ref _hasExited, 1);
                Exited?.Invoke(unchecked((int)exitCode));
            }
        }
        catch
        {
            Volatile.Write(ref _hasExited, 1);
        }
    }

    private void AppendPlainText(string rawChunk)
    {
        var stripped = OscRegex().Replace(rawChunk, string.Empty);
        stripped = AnsiRegex().Replace(stripped, string.Empty);
        stripped = stripped.Replace('\r', '\n');
        if (string.IsNullOrEmpty(stripped))
        {
            return;
        }

        lock (_bufferLock)
        {
            _plainTextBuffer.Append(stripped);
            if (_plainTextBuffer.Length > MaxRollingPlainTextChars)
            {
                _plainTextBuffer.Remove(0, _plainTextBuffer.Length - MaxRollingPlainTextChars);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_pseudoConsoleHandle != IntPtr.Zero)
        {
            ClosePseudoConsole(_pseudoConsoleHandle);
            _pseudoConsoleHandle = IntPtr.Zero;
        }

        lock (_writeLock)
        {
            _inputStream?.Dispose();
            _inputStream = null;
        }

        _outputStream?.Dispose();
        _outputStream = null;

        if (!HasExited && ProcessId > 0)
        {
            try
            {
                using var proc = Process.GetProcessById(ProcessId);
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Process may have already exited.
            }
        }

        if (_threadHandle != IntPtr.Zero)
        {
            CloseHandle(_threadHandle);
            _threadHandle = IntPtr.Zero;
        }

        if (_processHandle != IntPtr.Zero)
        {
            CloseHandle(_processHandle);
            _processHandle = IntPtr.Zero;
        }
    }

    private const uint INFINITE = 0xFFFFFFFF;

    [GeneratedRegex(@"\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)")]
    private static partial Regex OscRegex();

    [GeneratedRegex(@"\x1B(?:[@-Z\\-_]|\[[0-?]*[ -/]*[@-~])")]
    private static partial Regex AnsiRegex();

    [StructLayout(LayoutKind.Sequential)]
    private struct COORD
    {
        public short X;
        public short Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(
        out SafeFileHandle hReadPipe,
        out SafeFileHandle hWritePipe,
        IntPtr lpPipeAttributes,
        int nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int CreatePseudoConsole(
        COORD size,
        IntPtr hInput,
        IntPtr hOutput,
        uint dwFlags,
        out IntPtr phPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int ResizePseudoConsole(IntPtr hPC, COORD size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void ClosePseudoConsole(IntPtr hPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(
        IntPtr lpAttributeList,
        int dwAttributeCount,
        int dwFlags,
        ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(
        IntPtr lpAttributeList,
        uint dwFlags,
        IntPtr attribute,
        IntPtr lpValue,
        IntPtr cbSize,
        IntPtr lpPreviousValue,
        IntPtr lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        [In] ref STARTUPINFOEX lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
