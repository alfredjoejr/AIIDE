using System.Text.Json;

namespace AIIDE.Tests;

public sealed class WorkspaceToolsAndClientTests
{
    [Fact]
    public async Task WorkspaceTools_SymbolSearchAndRangedReadWork()
    {
        using var temp = new TempDirectoryScope();
        await File.WriteAllTextAsync(
            temp.SubPath("Service.cs"),
            "namespace Demo;\n// mention HelperService\npublic sealed class HelperService\n{\n    public void Run() { }\n}\n");

        var tools = new WorkspaceTools(temp.RootPath);

        var searchJson = await tools.ExecuteAsync(
            new AiToolCall("c1", "search_workspace", "{\"query\":\"HelperService\"}"),
            CancellationToken.None);
        using (var doc = JsonDocument.Parse(searchJson))
        {
            var results = doc.RootElement.GetProperty("results");
            Assert.True(results.GetArrayLength() >= 2);
            Assert.True(results[0].GetProperty("isSymbol").GetBoolean());
            Assert.Equal(3, results[0].GetProperty("line").GetInt32());
        }

        var rangedJson = await tools.ExecuteAsync(
            new AiToolCall("c2", "read_workspace_file", "{\"path\":\"Service.cs\",\"start_line\":3,\"end_line\":5}"),
            CancellationToken.None);
        using (var doc = JsonDocument.Parse(rangedJson))
        {
            Assert.Equal(3, doc.RootElement.GetProperty("startLine").GetInt32());
            Assert.Equal(5, doc.RootElement.GetProperty("endLine").GetInt32());
            Assert.Contains("HelperService", doc.RootElement.GetProperty("content").GetString());
        }
    }

    [Fact]
    public async Task WorkspaceTools_BlocksPathTraversalAndSensitiveFiles()
    {
        using var temp = new TempDirectoryScope();
        await File.WriteAllTextAsync(temp.SubPath(".env"), "SECRET=12345\n");
        var tools = new WorkspaceTools(temp.RootPath);

        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.ExecuteAsync(
            new AiToolCall("c1", "read_workspace_file", "{\"path\":\"../outside.txt\"}"),
            CancellationToken.None));

        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.ExecuteAsync(
            new AiToolCall("c2", "read_workspace_file", "{\"path\":\".env\"}"),
            CancellationToken.None));
    }

    [Fact]
    public void WorkspaceTools_InlineRelativePathValidationWorks()
    {
        using var temp = new TempDirectoryScope();

        Assert.True(WorkspaceTools.TryValidateInlineRelativePath(
            "sub/Main.cs", temp.RootPath, temp.RootPath, isDirectory: false, out var validNested, out _));
        Assert.EndsWith(Path.Combine("sub", "Main.cs"), validNested, StringComparison.OrdinalIgnoreCase);

        Assert.False(WorkspaceTools.TryValidateInlineRelativePath(
            "../escape.cs", temp.RootPath, temp.RootPath, isDirectory: false, out _, out _));

        Assert.False(WorkspaceTools.TryValidateInlineRelativePath(
            "bad*name.cs", temp.RootPath, temp.RootPath, isDirectory: false, out _, out _));
    }

    [Fact]
    public async Task WorkspaceTools_AutoTurboAppliesMultipleEditsAndProtectsDirtyTabs()
    {
        using var temp = new TempDirectoryScope();
        await File.WriteAllTextAsync(temp.SubPath("Service.cs"), "public class Old { }\n");
        var dirtyTarget = temp.SubPath("dirty.py");
        await File.WriteAllTextAsync(dirtyTarget, "print('unsaved')\n");

        var tools = new WorkspaceTools(temp.RootPath)
        {
            AutoApplyEdits = true,
            DirtyOpenFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                Path.GetFullPath(dirtyTarget)
            }
        };

        var existingJson = await tools.ExecuteAsync(
            new AiToolCall("t1", "propose_file_edit", "{\"path\":\"Service.cs\",\"content\":\"public class Service { }\\n\",\"summary\":\"Auto edit Service.cs\"}"),
            CancellationToken.None);
        using (var doc = JsonDocument.Parse(existingJson))
        {
            Assert.Equal("applied", doc.RootElement.GetProperty("status").GetString());
        }
        Assert.Contains("public class Service", await File.ReadAllTextAsync(temp.SubPath("Service.cs")));

        var nestedJson = await tools.ExecuteAsync(
            new AiToolCall("t2", "propose_file_edit", "{\"path\":\"sub2/auto.py\",\"content\":\"print('turbo')\\n\",\"summary\":\"Create nested file\"}"),
            CancellationToken.None);
        using (var doc = JsonDocument.Parse(nestedJson))
        {
            Assert.Equal("applied", doc.RootElement.GetProperty("status").GetString());
        }
        Assert.True(File.Exists(temp.SubPath("sub2", "auto.py")));
        Assert.Null(tools.PendingEdit);
        Assert.Equal(2, tools.DrainAutoAppliedEdits().Count);

        var dirtyFallbackJson = await tools.ExecuteAsync(
            new AiToolCall("t3", "propose_file_edit", "{\"path\":\"dirty.py\",\"content\":\"print('overwritten')\\n\",\"summary\":\"Edit dirty file\"}"),
            CancellationToken.None);
        using (var doc = JsonDocument.Parse(dirtyFallbackJson))
        {
            Assert.Equal("pending_review", doc.RootElement.GetProperty("status").GetString());
        }
        Assert.NotNull(tools.PendingEdit);
        Assert.Contains("unsaved", await File.ReadAllTextAsync(dirtyTarget));
    }

    [Fact]
    public async Task WorkspaceTools_ProposeEditAllowsEmptyContent()
    {
        using var temp = new TempDirectoryScope();
        var tools = new WorkspaceTools(temp.RootPath) { AutoApplyEdits = true };

        var json = await tools.ExecuteAsync(
            new AiToolCall("e1", "propose_file_edit", "{\"path\":\"pkg/__init__.py\",\"content\":\"\",\"summary\":\"Create empty package file\"}"),
            CancellationToken.None);
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("applied", doc.RootElement.GetProperty("status").GetString());
        var createdPath = temp.SubPath("pkg", "__init__.py");
        Assert.True(File.Exists(createdPath));
        Assert.Equal(0, new FileInfo(createdPath).Length);
    }

    [Fact]
    public async Task WorkspaceTools_DeleteFileWorksInReviewAndAutoModesAndEnforcesGuards()
    {
        using var temp = new TempDirectoryScope();
        await File.WriteAllTextAsync(temp.SubPath(".env"), "SECRET=1\n");
        var reviewTarget = temp.SubPath("remove-me.py");
        await File.WriteAllTextAsync(reviewTarget, "print('bye')\n");
        Directory.CreateDirectory(temp.SubPath("pkg"));
        await File.WriteAllTextAsync(temp.SubPath("pkg", "__init__.py"), string.Empty);

        var tools = new WorkspaceTools(temp.RootPath) { AutoApplyEdits = false };

        var reviewJson = await tools.ExecuteAsync(
            new AiToolCall("d1", "delete_workspace_file", "{\"path\":\"remove-me.py\",\"summary\":\"Delete unused file\"}"),
            CancellationToken.None);
        using (var doc = JsonDocument.Parse(reviewJson))
        {
            Assert.Equal("pending_review", doc.RootElement.GetProperty("status").GetString());
        }
        Assert.True(File.Exists(reviewTarget));
        Assert.True(tools.PendingEdit is { IsDelete: true });

        await tools.ApplyPendingEditAsync(tools.PendingEdit!, CancellationToken.None);
        Assert.False(File.Exists(reviewTarget));
        Assert.Null(tools.PendingEdit);

        tools.AutoApplyEdits = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.ExecuteAsync(
            new AiToolCall("d2", "delete_workspace_file", "{\"path\":\"pkg\",\"summary\":\"Should require recursive\"}"),
            CancellationToken.None));

        var autoDirJson = await tools.ExecuteAsync(
            new AiToolCall("d3", "delete_workspace_file", "{\"path\":\"pkg\",\"summary\":\"Delete pkg folder\",\"recursive\":true}"),
            CancellationToken.None);
        using (var doc = JsonDocument.Parse(autoDirJson))
        {
            Assert.Equal("deleted", doc.RootElement.GetProperty("status").GetString());
        }
        Assert.False(Directory.Exists(temp.SubPath("pkg")));

        var drained = tools.DrainAutoAppliedEdits();
        Assert.Single(drained);
        Assert.True(drained[0].IsDelete);
        Assert.True(drained[0].IsDirectory);

        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.ExecuteAsync(
            new AiToolCall("d4", "delete_workspace_file", "{\"path\":\".env\",\"summary\":\"Block env deletion\"}"),
            CancellationToken.None));
        Assert.True(File.Exists(temp.SubPath(".env")));
    }

    [Fact]
    public void NvidiaChatClient_ExtractMessageContentHandlesAllFormats()
    {
        using (var doc = JsonDocument.Parse("{\"content\":\"Hello Nemotron\"}"))
        {
            Assert.Equal("Hello Nemotron", NvidiaChatClient.ExtractMessageContent(doc.RootElement));
        }

        using (var doc = JsonDocument.Parse("{\"content\":[{\"type\":\"text\",\"text\":\"Part A \"},{\"type\":\"text\",\"text\":\"Part B\"}]}"))
        {
            Assert.Equal("Part A Part B", NvidiaChatClient.ExtractMessageContent(doc.RootElement));
        }

        using (var doc = JsonDocument.Parse("{\"content\":\"<think>internal reasoning</think>\\nFinal answer here.\"}"))
        {
            Assert.Equal("Final answer here.", NvidiaChatClient.ExtractMessageContent(doc.RootElement));
        }

        using (var doc = JsonDocument.Parse("{\"content\":null,\"reasoning_content\":\"Fallback reasoning text\"}"))
        {
            Assert.Equal("Fallback reasoning text", NvidiaChatClient.ExtractMessageContent(doc.RootElement));
        }
    }

    [Fact]
    public void NvidiaChatClient_BuildMessagesSerializesMultimodalImageUrlParts()
    {
        var messages = new List<AiMessage>
        {
            new("system", "You are helpful."),
            new("user", "Inspect this UI bug", Images:
            [
                new AiImageAttachment("bug.png", "image/png", "data:image/png;base64,iVBORw0KGgo=", 16)
            ])
        };

        var json = NvidiaChatClient.BuildMessages(messages).ToJsonString();
        using var doc = JsonDocument.Parse(json);
        var arr = doc.RootElement;

        Assert.Equal("You are helpful.", arr[0].GetProperty("content").GetString());

        var userContent = arr[1].GetProperty("content");
        Assert.Equal(JsonValueKind.Array, userContent.ValueKind);
        Assert.Equal("text", userContent[0].GetProperty("type").GetString());
        Assert.Equal("Inspect this UI bug", userContent[0].GetProperty("text").GetString());
        Assert.Equal("image_url", userContent[1].GetProperty("type").GetString());
        Assert.Equal("data:image/png;base64,iVBORw0KGgo=", userContent[1].GetProperty("image_url").GetProperty("url").GetString());
    }

    [Fact]
    public async Task NvidiaChatClient_ParseSseStreamAssemblesReasoningContentAndUsage()
    {
        var sse = string.Join("\n",
        [
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"checking layout...\"}}]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"content\":\"Hello \"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"from Vision\"}}]}",
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":120,\"completion_tokens\":45}}",
            "data: [DONE]",
            ""
        ]);

        await using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(sse));
        var progressUpdates = new List<string>();
        var completion = await NvidiaChatClient.ParseSseStreamAsync(
            stream,
            status => progressUpdates.Add(status),
            TimeSpan.FromSeconds(10),
            CancellationToken.None);

        Assert.Equal("Hello from Vision", completion.Content);
        Assert.Empty(completion.ToolCalls);
        Assert.Equal(120, completion.PromptTokens);
        Assert.Equal(45, completion.CompletionTokens);
        Assert.NotEmpty(progressUpdates);
    }

    [Fact]
    public async Task NvidiaChatClient_ParseSseStreamAssemblesFragmentedToolCalls()
    {
        var sse = string.Join("\n",
        [
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"name\":\"read_workspace_file\",\"arguments\":\"{\\\"path\\\":\"}}]}}]}",
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"\\\"app/globals.css\\\"}\"}}]}}]}",
            "data: [DONE]",
            ""
        ]);

        await using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(sse));
        var completion = await NvidiaChatClient.ParseSseStreamAsync(
            stream,
            onStreamProgress: null,
            TimeSpan.FromSeconds(10),
            CancellationToken.None);

        Assert.Single(completion.ToolCalls);
        Assert.Equal("call_1", completion.ToolCalls[0].Id);
        Assert.Equal("read_workspace_file", completion.ToolCalls[0].Name);
        Assert.Equal("{\"path\":\"app/globals.css\"}", completion.ToolCalls[0].Arguments);
    }

    [Fact]
    public void NvidiaChatClient_BuildEndpointAutoAppendsV1ForBareNgrokAndLocalhostUrls()
    {
        Assert.Equal(
            "https://demo-tunnel.ngrok-free.app/v1/chat/completions",
            NvidiaChatClient.BuildEndpoint("https://demo-tunnel.ngrok-free.app", "/chat/completions").AbsoluteUri);

        Assert.Equal(
            "https://demo-tunnel.ngrok-free.app/v1/models",
            NvidiaChatClient.BuildEndpoint("https://demo-tunnel.ngrok-free.app/v1", "/models").AbsoluteUri);

        Assert.Equal(
            "http://localhost:11434/v1/chat/completions",
            NvidiaChatClient.BuildEndpoint("http://localhost:11434", "/chat/completions").AbsoluteUri);
    }

    [Fact]
    public void NvidiaChatClient_BuildOllamaNativeEndpointStripsV1AndAppendsApiPath()
    {
        Assert.Equal(
            "https://demo-tunnel.ngrok-free.dev/api/chat",
            NvidiaChatClient.BuildOllamaNativeEndpoint("https://demo-tunnel.ngrok-free.dev/v1", "/api/chat").AbsoluteUri);

        Assert.Equal(
            "https://demo-tunnel.ngrok-free.dev/api/tags",
            NvidiaChatClient.BuildOllamaNativeEndpoint("https://demo-tunnel.ngrok-free.dev", "/api/tags").AbsoluteUri);

        Assert.Equal(
            "http://localhost:11434/api/chat",
            NvidiaChatClient.BuildOllamaNativeEndpoint("http://localhost:11434/v1/chat/completions", "/api/chat").AbsoluteUri);
    }

    [Fact]
    public void NvidiaChatClient_BuildOllamaMessagesConvertsToolArgsToJsonObjectAndExtractsBase64Images()
    {
        var toolCallsJson = """[{"id":"call_1","type":"function","function":{"name":"read_workspace_file","arguments":"{\"path\":\"README.md\"}"}}]""";
        var image = new AiImageAttachment("screen.png", "image/png", "data:image/png;base64,iVBORw0KGgo=", 11);

        var messages = new List<AiMessage>
        {
            new("user", "inspect", Images: [image]),
            new("assistant", null, ToolCallsJson: toolCallsJson),
            new("tool", "{\"ok\":true}", ToolCallId: "call_1", Name: "read_workspace_file")
        };

        var payload = NvidiaChatClient.BuildOllamaMessages(messages);
        Assert.Equal("iVBORw0KGgo=", payload[0]!["images"]![0]!.GetValue<string>());
        Assert.Equal("README.md", payload[1]!["tool_calls"]![0]!["function"]!["arguments"]!["path"]!.GetValue<string>());
        Assert.Equal("read_workspace_file", payload[2]!["tool_name"]!.GetValue<string>());
    }

    [Fact]
    public async Task NvidiaChatClient_ParseOllamaChatStreamAssemblesThinkingContentToolCallsAndUsage()
    {
        var ndjson = string.Join("\n",
        [
            "{\"model\":\"qwen3-coder:30b\",\"message\":{\"role\":\"assistant\",\"content\":\"\",\"thinking\":\"Checking workspace \"}}",
            "{\"model\":\"qwen3-coder:30b\",\"message\":{\"role\":\"assistant\",\"content\":\"Let me read that.\"}}",
            "{\"model\":\"qwen3-coder:30b\",\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"call_42\",\"function\":{\"name\":\"read_workspace_file\",\"arguments\":{\"path\":\"run.ps1\"}}}]},\"done\":true,\"prompt_eval_count\":310,\"eval_count\":27}",
            ""
        ]);

        await using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(ndjson));
        var progressUpdates = new List<string>();
        var completion = await NvidiaChatClient.ParseOllamaChatStreamAsync(
            stream,
            status => progressUpdates.Add(status),
            TimeSpan.FromSeconds(10),
            CancellationToken.None);

        Assert.Equal("Let me read that.", completion.Content);
        Assert.Single(completion.ToolCalls);
        Assert.Equal("call_42", completion.ToolCalls[0].Id);
        Assert.Equal("read_workspace_file", completion.ToolCalls[0].Name);
        Assert.Equal("{\"path\":\"run.ps1\"}", completion.ToolCalls[0].Arguments);
        Assert.Equal(310, completion.PromptTokens);
        Assert.Equal(27, completion.CompletionTokens);
        Assert.Contains(progressUpdates, s => s.StartsWith("Thinking...", StringComparison.Ordinal));
        Assert.Contains(progressUpdates, s => s.StartsWith("Preparing read_workspace_file", StringComparison.Ordinal));
    }

    [Fact]
    public void AiChatEntry_ContentSetterRaisesPropertyChanged()
    {
        var entry = new AiChatEntry("AIIDE", "Initial");
        var changedProps = new List<string?>();
        entry.PropertyChanged += (_, args) => changedProps.Add(args.PropertyName);

        entry.Content = "Initial";
        Assert.Empty(changedProps);

        entry.Content = "Updated answer";
        Assert.Single(changedProps);
        Assert.Equal(nameof(AiChatEntry.Content), changedProps[0]);
    }

    [Fact]
    public void AiCodingAgent_BuildSystemPromptIncludesActiveModelAndOmitsEmptyPlaceholders()
    {
        var prompt = AiCodingAgent.BuildSystemPrompt(
            activeModel: "qwen3-coder:30b",
            providerLabel: "Ollama",
            workspacePath: @"C:\repo\demo",
            editMode: AiEditMode.Auto,
            projectMemory: string.Empty,
            workingSummary: null,
            projectRules: [],
            activeCheckpoint: null);

        Assert.Contains("Active model: qwen3-coder:30b (provider: Ollama)", prompt);
        Assert.Contains("WITHOUT calling any tools", prompt);
        Assert.DoesNotContain("<project-rules>", prompt);
        Assert.DoesNotContain("<project-memory>", prompt);
        Assert.DoesNotContain("<active-checkpoint>", prompt);
    }

    [Fact]
    public async Task NvidiaChatClient_ParseOllamaChatStreamEmitsLiveVisibleContentWithoutUnclosedThinkTags()
    {
        var ndjson = string.Join("\n",
        [
            "{\"model\":\"qwen3-coder:30b\",\"message\":{\"role\":\"assistant\",\"content\":\"<think>hidden reasoning\"}}",
            "{\"model\":\"qwen3-coder:30b\",\"message\":{\"role\":\"assistant\",\"content\":\"</think>I am qwen3-coder:30b.\"},\"done\":true,\"prompt_eval_count\":90,\"eval_count\":12}",
            ""
        ]);

        await using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(ndjson));
        var partialContents = new List<string>();
        var approxTokens = new List<int>();
        var completion = await NvidiaChatClient.ParseOllamaChatStreamAsync(
            stream,
            onStreamProgress: null,
            TimeSpan.FromSeconds(10),
            CancellationToken.None,
            text => partialContents.Add(text),
            tokens => approxTokens.Add(tokens));

        Assert.Equal("I am qwen3-coder:30b.", completion.Content);
        Assert.Single(partialContents);
        Assert.Equal("I am qwen3-coder:30b.", partialContents[0]);
        Assert.DoesNotContain(partialContents, s => s.Contains("<think>", StringComparison.OrdinalIgnoreCase));
        Assert.NotEmpty(approxTokens);
    }

    [Fact]
    public async Task WorkspaceTools_LargeSourceFileIsIndexedForSearchAndAutoWindowedOnRead()
    {
        using var temp = new TempDirectoryScope();
        var sb = new System.Text.StringBuilder();
        for (var i = 1; i <= 2500; i++)
        {
            if (i == 1800)
            {
                sb.AppendLine("    private async Task RecordEpisodicTraceAsync() { await Task.CompletedTask; }");
            }
            else
            {
                sb.AppendLine($"    // Padding line {i:D4}: 0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ");
            }
        }
        await File.WriteAllTextAsync(temp.SubPath("BigView.cs"), sb.ToString());
        Assert.True(new FileInfo(temp.SubPath("BigView.cs")).Length > 80_000);

        var tools = new WorkspaceTools(temp.RootPath);

        var searchJson = await tools.ExecuteAsync(
            new AiToolCall("s1", "search_workspace", "{\"query\":\"RecordEpisodicTraceAsync\"}"),
            CancellationToken.None);
        using (var doc = JsonDocument.Parse(searchJson))
        {
            var results = doc.RootElement.GetProperty("results");
            Assert.True(results.GetArrayLength() >= 1);
            Assert.Equal("BigView.cs", results[0].GetProperty("path").GetString());
            Assert.Equal(1800, results[0].GetProperty("line").GetInt32());
        }

        var readJson = await tools.ExecuteAsync(
            new AiToolCall("r1", "read_workspace_file", "{\"path\":\"BigView.cs\"}"),
            CancellationToken.None);
        using (var doc = JsonDocument.Parse(readJson))
        {
            Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
            Assert.Equal(1, doc.RootElement.GetProperty("startLine").GetInt32());
            Assert.Equal(400, doc.RootElement.GetProperty("endLine").GetInt32());
            Assert.True(doc.RootElement.GetProperty("totalLines").GetInt32() >= 2500);
            Assert.Contains("Large file", doc.RootElement.GetProperty("note").GetString());
        }
    }
}
