using System.Text;

namespace AIIDE.Tests;

public sealed class ConPtyTerminalTests
{
    [Fact]
    public void TerminalProfile_DiscoversAtLeastOneShell()
    {
        var profiles = TerminalProfile.DiscoverAvailable();

        Assert.NotEmpty(profiles);
    }

    [Fact]
    public async Task ConPtyTerminalSession_EchoResizeAndCleanExit()
    {
        using var temp = new TempDirectoryScope();
        var cmdProfile = TerminalProfile.DiscoverAvailable().FirstOrDefault(p => p.Id == "cmd")
            ?? TerminalProfile.GetDefault();

        var output = new StringBuilder();
        var exitTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var session = new ConPtyTerminalSession("test-term", cmdProfile, temp.RootPath, initialCols: 80, initialRows: 24);
        session.OutputReceived += chunk =>
        {
            lock (output)
            {
                output.Append(chunk);
            }
        };
        session.Exited += code => exitTcs.TrySetResult(code);

        await Task.Delay(300);
        session.Resize(100, 30);
        session.Write("echo AIIDE_TEST_OK\r\n");

        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (DateTime.UtcNow < deadline)
        {
            if (session.GetRecentPlainText().Contains("AIIDE_TEST_OK", StringComparison.Ordinal))
            {
                break;
            }
            await Task.Delay(100);
        }

        Assert.Contains("AIIDE_TEST_OK", session.GetRecentPlainText(), StringComparison.Ordinal);

        session.Write("exit\r\n");
        var completed = await Task.WhenAny(exitTcs.Task, Task.Delay(5000));
        Assert.Equal(exitTcs.Task, completed);
        Assert.Equal(0, await exitTcs.Task);
    }
}
