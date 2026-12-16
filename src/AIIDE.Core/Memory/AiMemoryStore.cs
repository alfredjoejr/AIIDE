using Microsoft.Data.Sqlite;
using System.Text;
using System.Text.Json;

namespace AIIDE.Memory;

public sealed class AiMemoryStore
{
    private readonly string _connectionString;
    private bool _ftsAvailable;

    public AiMemoryStore(string? databasePath = null)
    {
        string targetPath;
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AIIDE");
            Directory.CreateDirectory(directory);
            targetPath = Path.Combine(directory, "ai-memory.db");
        }
        else
        {
            var fullPath = Path.GetFullPath(databasePath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            targetPath = fullPath;
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = targetPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
    }

    public async Task InitializeAsync()
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA foreign_keys = ON;

                CREATE TABLE IF NOT EXISTS conversations (
                    id TEXT PRIMARY KEY,
                    workspace_path TEXT NOT NULL UNIQUE,
                    updated_utc TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS messages (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
                    role TEXT NOT NULL,
                    content TEXT,
                    tool_call_id TEXT,
                    name TEXT,
                    tool_calls_json TEXT,
                    prompt_tokens INTEGER NOT NULL DEFAULT 0,
                    completion_tokens INTEGER NOT NULL DEFAULT 0,
                    created_utc TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_messages_conversation
                    ON messages(conversation_id, id);

                CREATE TABLE IF NOT EXISTS project_memory (
                    workspace_path TEXT PRIMARY KEY,
                    content TEXT NOT NULL,
                    updated_utc TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS pending_edits (
                    workspace_path TEXT PRIMARY KEY,
                    edit_json TEXT NOT NULL,
                    updated_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS conversation_summaries (
                    conversation_id TEXT PRIMARY KEY REFERENCES conversations(id) ON DELETE CASCADE,
                    summary TEXT NOT NULL,
                    summarized_up_to_message_id INTEGER NOT NULL DEFAULT 0,
                    updated_utc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS semantic_memories (
                    client_id TEXT PRIMARY KEY,
                    workspace_key TEXT NOT NULL,
                    workspace_name TEXT NOT NULL DEFAULT '',
                    category TEXT NOT NULL DEFAULT 'fact',
                    title TEXT NOT NULL,
                    content TEXT NOT NULL,
                    tags_json TEXT NOT NULL DEFAULT '[]',
                    source_model TEXT,
                    embedding_model TEXT,
                    embedding_json TEXT,
                    updated_utc TEXT NOT NULL,
                    dirty_sync INTEGER NOT NULL DEFAULT 1
                );
                CREATE INDEX IF NOT EXISTS idx_semantic_memories_workspace
                    ON semantic_memories(workspace_key, updated_utc DESC);

                CREATE TABLE IF NOT EXISTS episodic_memories (
                    client_id TEXT PRIMARY KEY,
                    workspace_key TEXT NOT NULL,
                    workspace_name TEXT NOT NULL DEFAULT '',
                    event_type TEXT NOT NULL,
                    summary TEXT NOT NULL,
                    what_failed TEXT,
                    what_fixed_it TEXT,
                    related_files_json TEXT NOT NULL DEFAULT '[]',
                    source_model TEXT,
                    created_utc TEXT NOT NULL,
                    dirty_sync INTEGER NOT NULL DEFAULT 1
                );
                CREATE INDEX IF NOT EXISTS idx_episodic_memories_workspace
                    ON episodic_memories(workspace_key, created_utc DESC);

                CREATE TABLE IF NOT EXISTS task_checkpoints (
                    client_id TEXT PRIMARY KEY,
                    workspace_key TEXT NOT NULL,
                    workspace_name TEXT NOT NULL DEFAULT '',
                    task_title TEXT NOT NULL,
                    status TEXT NOT NULL DEFAULT 'in_progress',
                    completed_steps_json TEXT NOT NULL DEFAULT '[]',
                    remaining_steps_json TEXT NOT NULL DEFAULT '[]',
                    active_files_json TEXT NOT NULL DEFAULT '[]',
                    notes TEXT NOT NULL DEFAULT '',
                    source_model TEXT,
                    updated_utc TEXT NOT NULL,
                    dirty_sync INTEGER NOT NULL DEFAULT 1
                );
                CREATE INDEX IF NOT EXISTS idx_task_checkpoints_workspace_status
                    ON task_checkpoints(workspace_key, status, updated_utc DESC);
                """;
            await command.ExecuteNonQueryAsync();
        }

        try
        {
            await using var ftsCommand = connection.CreateCommand();
            ftsCommand.CommandText = """
                CREATE VIRTUAL TABLE IF NOT EXISTS semantic_memories_fts
                USING fts5(client_id UNINDEXED, title, content, tags);

                CREATE VIRTUAL TABLE IF NOT EXISTS episodic_memories_fts
                USING fts5(client_id UNINDEXED, summary, what_failed, what_fixed_it);
                """;
            await ftsCommand.ExecuteNonQueryAsync();
            _ftsAvailable = true;
        }
        catch (SqliteException)
        {
            _ftsAvailable = false;
        }
    }

    public async Task<string> GetOrCreateConversationIdAsync(string workspacePath)
    {
        await using var connection = await OpenConnectionAsync();
        var id = Guid.NewGuid().ToString("N");
        await using (var insert = connection.CreateCommand())
        {
            insert.CommandText = """
                INSERT INTO conversations (id, workspace_path, updated_utc)
                VALUES ($id, $workspace, $updated)
                ON CONFLICT(workspace_path) DO NOTHING;
                """;
            insert.Parameters.AddWithValue("$id", id);
            insert.Parameters.AddWithValue("$workspace", workspacePath);
            insert.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
            await insert.ExecuteNonQueryAsync();
        }

        await using var select = connection.CreateCommand();
        select.CommandText = "SELECT id FROM conversations WHERE workspace_path = $workspace;";
        select.Parameters.AddWithValue("$workspace", workspacePath);
        return (string?)await select.ExecuteScalarAsync()
            ?? throw new InvalidOperationException("Could not load the workspace conversation.");
    }

    public async Task<IReadOnlyList<AiMessage>> GetRecentMessagesAsync(string conversationId, int limit = 40)
    {
        var stored = await GetRecentStoredMessagesAsync(conversationId, limit);
        return stored.Select(item => item.Message).ToList();
    }

    public async Task<IReadOnlyList<StoredAiMessage>> GetRecentStoredMessagesAsync(
        string conversationId,
        int limit = 40)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, role, content, tool_call_id, name, tool_calls_json, prompt_tokens, completion_tokens
            FROM messages
            WHERE conversation_id = $conversation
            ORDER BY id DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$conversation", conversationId);
        command.Parameters.AddWithValue("$limit", limit);

        var messages = new List<StoredAiMessage>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            messages.Add(new StoredAiMessage(
                reader.GetInt64(0),
                new AiMessage(
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.GetInt32(6),
                    reader.GetInt32(7))));
        }

        messages.Reverse();
        return messages;
    }

    public async Task<IReadOnlyList<StoredAiMessage>> GetMessagesAfterAsync(
        string conversationId,
        long afterMessageId,
        int limit = 200)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, role, content, tool_call_id, name, tool_calls_json, prompt_tokens, completion_tokens
            FROM messages
            WHERE conversation_id = $conversation AND id > $afterId
            ORDER BY id ASC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$conversation", conversationId);
        command.Parameters.AddWithValue("$afterId", afterMessageId);
        command.Parameters.AddWithValue("$limit", limit);

        var messages = new List<StoredAiMessage>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            messages.Add(new StoredAiMessage(
                reader.GetInt64(0),
                new AiMessage(
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.GetInt32(6),
                    reader.GetInt32(7))));
        }

        return messages;
    }

    public async Task<int> GetMessageCountAsync(string conversationId)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM messages WHERE conversation_id = $conversation;";
        command.Parameters.AddWithValue("$conversation", conversationId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    public async Task<long> SaveMessageAsync(string conversationId, AiMessage message)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO messages (
                conversation_id, role, content, tool_call_id, name, tool_calls_json,
                prompt_tokens, completion_tokens, created_utc
            )
            VALUES (
                $conversation, $role, $content, $toolCallId, $name, $toolCalls,
                $promptTokens, $completionTokens, $created
            );
            UPDATE conversations SET updated_utc = $created WHERE id = $conversation;
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$conversation", conversationId);
        command.Parameters.AddWithValue("$role", message.Role);
        command.Parameters.AddWithValue("$content", (object?)message.Content ?? DBNull.Value);
        command.Parameters.AddWithValue("$toolCallId", (object?)message.ToolCallId ?? DBNull.Value);
        command.Parameters.AddWithValue("$name", (object?)message.Name ?? DBNull.Value);
        command.Parameters.AddWithValue("$toolCalls", (object?)message.ToolCallsJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$promptTokens", message.PromptTokens);
        command.Parameters.AddWithValue("$completionTokens", message.CompletionTokens);
        command.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O"));
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    public async Task DeleteMessagesFromIdAsync(string conversationId, long fromMessageId)
    {
        await using var connection = await OpenConnectionAsync();
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync();
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                DELETE FROM conversation_summaries
                WHERE conversation_id = $conversation AND summarized_up_to_message_id >= $fromId;
                DELETE FROM messages
                WHERE conversation_id = $conversation AND id >= $fromId;
                """;
            cmd.Parameters.AddWithValue("$conversation", conversationId);
            cmd.Parameters.AddWithValue("$fromId", fromMessageId);
            await cmd.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
    }

    public async Task<ConversationSummary?> GetConversationSummaryAsync(string conversationId)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT summary, summarized_up_to_message_id, updated_utc
            FROM conversation_summaries
            WHERE conversation_id = $conversation;
            """;
        command.Parameters.AddWithValue("$conversation", conversationId);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }
        return new ConversationSummary(
            reader.GetString(0),
            reader.GetInt64(1),
            DateTimeOffset.Parse(reader.GetString(2)));
    }

    public async Task SaveConversationSummaryAsync(
        string conversationId,
        string summary,
        long upToMessageId)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO conversation_summaries (conversation_id, summary, summarized_up_to_message_id, updated_utc)
            VALUES ($conversation, $summary, $upTo, $updated)
            ON CONFLICT(conversation_id) DO UPDATE SET
                summary = excluded.summary,
                summarized_up_to_message_id = excluded.summarized_up_to_message_id,
                updated_utc = excluded.updated_utc;
            """;
        command.Parameters.AddWithValue("$conversation", conversationId);
        command.Parameters.AddWithValue("$summary", summary);
        command.Parameters.AddWithValue("$upTo", upToMessageId);
        command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync();
    }

    public async Task ClearConversationMessagesAsync(string conversationId)
    {
        await using var connection = await OpenConnectionAsync();
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync();
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                DELETE FROM conversation_summaries WHERE conversation_id = $conversation;
                DELETE FROM messages WHERE conversation_id = $conversation;
                """;
            cmd.Parameters.AddWithValue("$conversation", conversationId);
            await cmd.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
    }

    public async Task<string> GetProjectMemoryAsync(string workspacePath)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT content FROM project_memory WHERE workspace_path = $workspace;";
        command.Parameters.AddWithValue("$workspace", workspacePath);
        return (string?)await command.ExecuteScalarAsync() ?? string.Empty;
    }

    public async Task SaveProjectMemoryAsync(string workspacePath, string content)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO project_memory (workspace_path, content, updated_utc)
            VALUES ($workspace, $content, $updated)
            ON CONFLICT(workspace_path) DO UPDATE SET
                content = excluded.content,
                updated_utc = excluded.updated_utc;
            """;
        command.Parameters.AddWithValue("$workspace", workspacePath);
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync();
    }

    public async Task<PendingFileEdit?> GetPendingEditAsync(string workspacePath)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT edit_json FROM pending_edits WHERE workspace_path = $workspace;";
        command.Parameters.AddWithValue("$workspace", workspacePath);
        var json = (string?)await command.ExecuteScalarAsync();
        return json is null ? null : JsonSerializer.Deserialize<PendingFileEdit>(json);
    }

    public async Task SavePendingEditAsync(string workspacePath, PendingFileEdit edit)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO pending_edits (workspace_path, edit_json, updated_utc)
            VALUES ($workspace, $edit, $updated)
            ON CONFLICT(workspace_path) DO UPDATE SET
                edit_json = excluded.edit_json,
                updated_utc = excluded.updated_utc;
            """;
        command.Parameters.AddWithValue("$workspace", workspacePath);
        command.Parameters.AddWithValue("$edit", JsonSerializer.Serialize(edit));
        command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync();
    }

    public async Task DeletePendingEditAsync(string workspacePath)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM pending_edits WHERE workspace_path = $workspace;";
        command.Parameters.AddWithValue("$workspace", workspacePath);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<(long Prompt, long Completion)> GetUsageAsync(string conversationId)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE(SUM(prompt_tokens), 0), COALESCE(SUM(completion_tokens), 0)
            FROM messages
            WHERE conversation_id = $conversation;
            """;
        command.Parameters.AddWithValue("$conversation", conversationId);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return (0, 0);
        }
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    // Layer 3: Semantic Memory

    public async Task UpsertSemanticMemoryAsync(SemanticMemoryEntry entry)
    {
        await using var connection = await OpenConnectionAsync();
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync();

        var tagsJson = JsonSerializer.Serialize(entry.Tags);
        var tagsText = string.Join(' ', entry.Tags);
        var embeddingJson = entry.Embedding is { Length: > 0 }
            ? JsonSerializer.Serialize(entry.Embedding)
            : null;

        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO semantic_memories (
                    client_id, workspace_key, workspace_name, category, title, content,
                    tags_json, source_model, embedding_model, embedding_json, updated_utc, dirty_sync
                )
                VALUES (
                    $clientId, $wsKey, $wsName, $category, $title, $content,
                    $tagsJson, $sourceModel, $embeddingModel, $embeddingJson, $updatedUtc, $dirtySync
                )
                ON CONFLICT(client_id) DO UPDATE SET
                    workspace_key = excluded.workspace_key,
                    workspace_name = excluded.workspace_name,
                    category = excluded.category,
                    title = excluded.title,
                    content = excluded.content,
                    tags_json = excluded.tags_json,
                    source_model = excluded.source_model,
                    embedding_model = excluded.embedding_model,
                    embedding_json = excluded.embedding_json,
                    updated_utc = excluded.updated_utc,
                    dirty_sync = excluded.dirty_sync;
                """;
            cmd.Parameters.AddWithValue("$clientId", entry.ClientId);
            cmd.Parameters.AddWithValue("$wsKey", entry.WorkspaceKey);
            cmd.Parameters.AddWithValue("$wsName", entry.WorkspaceName);
            cmd.Parameters.AddWithValue("$category", entry.Category);
            cmd.Parameters.AddWithValue("$title", entry.Title);
            cmd.Parameters.AddWithValue("$content", entry.Content);
            cmd.Parameters.AddWithValue("$tagsJson", tagsJson);
            cmd.Parameters.AddWithValue("$sourceModel", (object?)entry.SourceModel ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$embeddingModel", (object?)entry.EmbeddingModel ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$embeddingJson", (object?)embeddingJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$updatedUtc", entry.UpdatedUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$dirtySync", entry.DirtySync ? 1 : 0);
            await cmd.ExecuteNonQueryAsync();
        }

        if (_ftsAvailable)
        {
            await using var ftsCmd = connection.CreateCommand();
            ftsCmd.Transaction = tx;
            ftsCmd.CommandText = """
                DELETE FROM semantic_memories_fts WHERE client_id = $clientId;
                INSERT INTO semantic_memories_fts (client_id, title, content, tags)
                VALUES ($clientId, $title, $content, $tags);
                """;
            ftsCmd.Parameters.AddWithValue("$clientId", entry.ClientId);
            ftsCmd.Parameters.AddWithValue("$title", entry.Title);
            ftsCmd.Parameters.AddWithValue("$content", entry.Content);
            ftsCmd.Parameters.AddWithValue("$tags", tagsText);
            await ftsCmd.ExecuteNonQueryAsync();
        }

        await tx.CommitAsync();
    }

    public async Task DeleteSemanticMemoryAsync(string clientId)
    {
        await using var connection = await OpenConnectionAsync();
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync();
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM semantic_memories WHERE client_id = $clientId;";
            cmd.Parameters.AddWithValue("$clientId", clientId);
            await cmd.ExecuteNonQueryAsync();
        }
        if (_ftsAvailable)
        {
            await using var ftsCmd = connection.CreateCommand();
            ftsCmd.Transaction = tx;
            ftsCmd.CommandText = "DELETE FROM semantic_memories_fts WHERE client_id = $clientId;";
            ftsCmd.Parameters.AddWithValue("$clientId", clientId);
            await ftsCmd.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
    }

    public async Task<IReadOnlyList<SemanticMemoryEntry>> ListSemanticMemoriesAsync(
        string workspaceKey,
        int limit = 100)
    {
        await using var connection = await OpenConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT client_id, workspace_key, workspace_name, category, title, content,
                   tags_json, source_model, embedding_model, embedding_json, updated_utc, dirty_sync
            FROM semantic_memories
            WHERE workspace_key IN ($wsKey, 'global')
            ORDER BY updated_utc DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$wsKey", workspaceKey);
        cmd.Parameters.AddWithValue("$limit", limit);

        var items = new List<SemanticMemoryEntry>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            items.Add(ReadSemanticMemory(reader));
        }
        return items;
    }

    public async Task<IReadOnlyList<SemanticMemoryEntry>> HybridSearchSemanticMemoriesAsync(
        string workspaceKey,
        string queryText,
        float[]? queryEmbedding,
        string? embeddingModel,
        int matchCount = 8)
    {
        var entries = await ListSemanticMemoriesAsync(workspaceKey, limit: 300);
        if (entries.Count == 0)
        {
            return [];
        }

        var byId = entries.ToDictionary(e => e.ClientId, StringComparer.Ordinal);
        var fullTextRanks = new Dictionary<string, int>(StringComparer.Ordinal);

        var ftsQuery = BuildFts5Query(queryText);
        if (!string.IsNullOrEmpty(ftsQuery))
        {
            if (_ftsAvailable)
            {
                try
                {
                    await using var connection = await OpenConnectionAsync();
                    await using var cmd = connection.CreateCommand();
                    cmd.CommandText = """
                        SELECT s.client_id
                        FROM semantic_memories_fts f
                        JOIN semantic_memories s ON s.client_id = f.client_id
                        WHERE s.workspace_key IN ($wsKey, 'global')
                          AND semantic_memories_fts MATCH $query
                        ORDER BY bm25(semantic_memories_fts)
                        LIMIT $limit;
                        """;
                    cmd.Parameters.AddWithValue("$wsKey", workspaceKey);
                    cmd.Parameters.AddWithValue("$query", ftsQuery);
                    cmd.Parameters.AddWithValue("$limit", Math.Clamp(matchCount, 1, 30) * 2);

                    await using var reader = await cmd.ExecuteReaderAsync();
                    var rank = 1;
                    while (await reader.ReadAsync())
                    {
                        var id = reader.GetString(0);
                        if (byId.ContainsKey(id))
                        {
                            fullTextRanks[id] = rank++;
                        }
                    }
                }
                catch (SqliteException)
                {
                    ComputeFallbackLexicalRanks(entries, queryText, fullTextRanks, matchCount * 2);
                }
            }
            else
            {
                ComputeFallbackLexicalRanks(entries, queryText, fullTextRanks, matchCount * 2);
            }
        }

        var semanticRanks = new Dictionary<string, int>(StringComparer.Ordinal);
        if (queryEmbedding is { Length: > 0 })
        {
            var rankedVectors = entries
                .Where(e => e.Embedding is { Length: > 0 } &&
                            (string.IsNullOrWhiteSpace(embeddingModel) ||
                             string.Equals(e.EmbeddingModel, embeddingModel, StringComparison.OrdinalIgnoreCase)))
                .Select(e => new { e.ClientId, Similarity = DotProduct(e.Embedding!, queryEmbedding) })
                .OrderByDescending(x => x.Similarity)
                .Take(Math.Clamp(matchCount, 1, 30) * 2)
                .ToList();

            var rank = 1;
            foreach (var item in rankedVectors)
            {
                semanticRanks[item.ClientId] = rank++;
            }
        }

        const double rrfK = 50.0;
        var scored = new List<SemanticMemoryEntry>();
        foreach (var id in fullTextRanks.Keys.Union(semanticRanks.Keys, StringComparer.Ordinal))
        {
            var score = 0.0;
            if (fullTextRanks.TryGetValue(id, out var ftRank))
            {
                score += 1.0 / (rrfK + ftRank);
            }
            if (semanticRanks.TryGetValue(id, out var semRank))
            {
                score += 1.0 / (rrfK + semRank);
            }
            scored.Add(byId[id] with { Score = score });
        }

        if (scored.Count == 0)
        {
            return entries.Take(matchCount).ToList();
        }

        return scored
            .OrderByDescending(e => e.Score)
            .ThenByDescending(e => e.UpdatedUtc)
            .Take(matchCount)
            .ToList();
    }

    // Layer 4: Episodic Memory & Task Checkpoints

    public async Task UpsertEpisodicMemoryAsync(EpisodicMemoryEntry entry)
    {
        await using var connection = await OpenConnectionAsync();
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync();

        var relatedFilesJson = JsonSerializer.Serialize(entry.RelatedFiles);
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO episodic_memories (
                    client_id, workspace_key, workspace_name, event_type, summary,
                    what_failed, what_fixed_it, related_files_json, source_model, created_utc, dirty_sync
                )
                VALUES (
                    $clientId, $wsKey, $wsName, $eventType, $summary,
                    $whatFailed, $whatFixedIt, $relatedFilesJson, $sourceModel, $createdUtc, $dirtySync
                )
                ON CONFLICT(client_id) DO UPDATE SET
                    workspace_key = excluded.workspace_key,
                    workspace_name = excluded.workspace_name,
                    event_type = excluded.event_type,
                    summary = excluded.summary,
                    what_failed = excluded.what_failed,
                    what_fixed_it = excluded.what_fixed_it,
                    related_files_json = excluded.related_files_json,
                    source_model = excluded.source_model,
                    created_utc = excluded.created_utc,
                    dirty_sync = excluded.dirty_sync;
                """;
            cmd.Parameters.AddWithValue("$clientId", entry.ClientId);
            cmd.Parameters.AddWithValue("$wsKey", entry.WorkspaceKey);
            cmd.Parameters.AddWithValue("$wsName", entry.WorkspaceName);
            cmd.Parameters.AddWithValue("$eventType", entry.EventType);
            cmd.Parameters.AddWithValue("$summary", entry.Summary);
            cmd.Parameters.AddWithValue("$whatFailed", (object?)entry.WhatFailed ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$whatFixedIt", (object?)entry.WhatFixedIt ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$relatedFilesJson", relatedFilesJson);
            cmd.Parameters.AddWithValue("$sourceModel", (object?)entry.SourceModel ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$createdUtc", entry.CreatedUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$dirtySync", entry.DirtySync ? 1 : 0);
            await cmd.ExecuteNonQueryAsync();
        }

        if (_ftsAvailable)
        {
            await using var ftsCmd = connection.CreateCommand();
            ftsCmd.Transaction = tx;
            ftsCmd.CommandText = """
                DELETE FROM episodic_memories_fts WHERE client_id = $clientId;
                INSERT INTO episodic_memories_fts (client_id, summary, what_failed, what_fixed_it)
                VALUES ($clientId, $summary, $whatFailed, $whatFixedIt);
                """;
            ftsCmd.Parameters.AddWithValue("$clientId", entry.ClientId);
            ftsCmd.Parameters.AddWithValue("$summary", entry.Summary);
            ftsCmd.Parameters.AddWithValue("$whatFailed", entry.WhatFailed ?? string.Empty);
            ftsCmd.Parameters.AddWithValue("$whatFixedIt", entry.WhatFixedIt ?? string.Empty);
            await ftsCmd.ExecuteNonQueryAsync();
        }

        await tx.CommitAsync();
    }

    public async Task<IReadOnlyList<EpisodicMemoryEntry>> ListEpisodicMemoriesAsync(
        string workspaceKey,
        int limit = 50)
    {
        await using var connection = await OpenConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT client_id, workspace_key, workspace_name, event_type, summary,
                   what_failed, what_fixed_it, related_files_json, source_model, created_utc, dirty_sync
            FROM episodic_memories
            WHERE workspace_key = $wsKey
            ORDER BY created_utc DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$wsKey", workspaceKey);
        cmd.Parameters.AddWithValue("$limit", limit);

        var items = new List<EpisodicMemoryEntry>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            items.Add(ReadEpisodicMemory(reader));
        }
        return items;
    }

    public async Task<IReadOnlyList<EpisodicMemoryEntry>> SearchEpisodicMemoriesAsync(
        string workspaceKey,
        string queryText,
        int limit = 6)
    {
        var results = new List<EpisodicMemoryEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ftsQuery = BuildFts5Query(queryText);

        if (_ftsAvailable && !string.IsNullOrEmpty(ftsQuery))
        {
            try
            {
                await using var connection = await OpenConnectionAsync();
                await using var cmd = connection.CreateCommand();
                cmd.CommandText = """
                    SELECT e.client_id, e.workspace_key, e.workspace_name, e.event_type, e.summary,
                           e.what_failed, e.what_fixed_it, e.related_files_json, e.source_model, e.created_utc, e.dirty_sync
                    FROM episodic_memories_fts f
                    JOIN episodic_memories e ON e.client_id = f.client_id
                    WHERE e.workspace_key = $wsKey
                      AND episodic_memories_fts MATCH $query
                    ORDER BY bm25(episodic_memories_fts), e.created_utc DESC
                    LIMIT $limit;
                    """;
                cmd.Parameters.AddWithValue("$wsKey", workspaceKey);
                cmd.Parameters.AddWithValue("$query", ftsQuery);
                cmd.Parameters.AddWithValue("$limit", limit);

                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var item = ReadEpisodicMemory(reader);
                    if (seen.Add(item.ClientId))
                    {
                        results.Add(item);
                    }
                }
            }
            catch (SqliteException)
            {
                // Fall back to recent list below.
            }
        }

        if (results.Count < limit)
        {
            var recent = await ListEpisodicMemoriesAsync(workspaceKey, limit * 2);
            foreach (var item in recent)
            {
                if (results.Count >= limit)
                {
                    break;
                }
                if (seen.Add(item.ClientId))
                {
                    results.Add(item);
                }
            }
        }

        return results;
    }

    public async Task UpsertTaskCheckpointAsync(TaskCheckpointEntry entry)
    {
        await using var connection = await OpenConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO task_checkpoints (
                client_id, workspace_key, workspace_name, task_title, status,
                completed_steps_json, remaining_steps_json, active_files_json,
                notes, source_model, updated_utc, dirty_sync
            )
            VALUES (
                $clientId, $wsKey, $wsName, $taskTitle, $status,
                $completedJson, $remainingJson, $activeFilesJson,
                $notes, $sourceModel, $updatedUtc, $dirtySync
            )
            ON CONFLICT(client_id) DO UPDATE SET
                workspace_key = excluded.workspace_key,
                workspace_name = excluded.workspace_name,
                task_title = excluded.task_title,
                status = excluded.status,
                completed_steps_json = excluded.completed_steps_json,
                remaining_steps_json = excluded.remaining_steps_json,
                active_files_json = excluded.active_files_json,
                notes = excluded.notes,
                source_model = excluded.source_model,
                updated_utc = excluded.updated_utc,
                dirty_sync = excluded.dirty_sync;
            """;
        cmd.Parameters.AddWithValue("$clientId", entry.ClientId);
        cmd.Parameters.AddWithValue("$wsKey", entry.WorkspaceKey);
        cmd.Parameters.AddWithValue("$wsName", entry.WorkspaceName);
        cmd.Parameters.AddWithValue("$taskTitle", entry.TaskTitle);
        cmd.Parameters.AddWithValue("$status", entry.Status);
        cmd.Parameters.AddWithValue("$completedJson", JsonSerializer.Serialize(entry.CompletedSteps));
        cmd.Parameters.AddWithValue("$remainingJson", JsonSerializer.Serialize(entry.RemainingSteps));
        cmd.Parameters.AddWithValue("$activeFilesJson", JsonSerializer.Serialize(entry.ActiveFiles));
        cmd.Parameters.AddWithValue("$notes", entry.Notes);
        cmd.Parameters.AddWithValue("$sourceModel", (object?)entry.SourceModel ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$updatedUtc", entry.UpdatedUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$dirtySync", entry.DirtySync ? 1 : 0);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<TaskCheckpointEntry?> GetActiveCheckpointAsync(string workspaceKey)
    {
        await using var connection = await OpenConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT client_id, workspace_key, workspace_name, task_title, status,
                   completed_steps_json, remaining_steps_json, active_files_json,
                   notes, source_model, updated_utc, dirty_sync
            FROM task_checkpoints
            WHERE workspace_key = $wsKey AND status IN ('in_progress', 'paused')
            ORDER BY updated_utc DESC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$wsKey", workspaceKey);
        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadTaskCheckpoint(reader) : null;
    }

    public async Task<IReadOnlyList<TaskCheckpointEntry>> ListCheckpointsAsync(
        string workspaceKey,
        int limit = 20)
    {
        await using var connection = await OpenConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT client_id, workspace_key, workspace_name, task_title, status,
                   completed_steps_json, remaining_steps_json, active_files_json,
                   notes, source_model, updated_utc, dirty_sync
            FROM task_checkpoints
            WHERE workspace_key = $wsKey
            ORDER BY updated_utc DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$wsKey", workspaceKey);
        cmd.Parameters.AddWithValue("$limit", limit);

        var items = new List<TaskCheckpointEntry>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            items.Add(ReadTaskCheckpoint(reader));
        }
        return items;
    }

    // Sync queue helpers

    public async Task<IReadOnlyList<SemanticMemoryEntry>> GetDirtySemanticMemoriesAsync(int limit = 100)
    {
        await using var connection = await OpenConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT client_id, workspace_key, workspace_name, category, title, content,
                   tags_json, source_model, embedding_model, embedding_json, updated_utc, dirty_sync
            FROM semantic_memories
            WHERE dirty_sync = 1
            ORDER BY updated_utc ASC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        var items = new List<SemanticMemoryEntry>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            items.Add(ReadSemanticMemory(reader));
        }
        return items;
    }

    public async Task MarkSemanticMemoriesSyncedAsync(IEnumerable<string> clientIds)
    {
        await MarkTableSyncedAsync("semantic_memories", clientIds);
    }

    public async Task<IReadOnlyList<EpisodicMemoryEntry>> GetDirtyEpisodicMemoriesAsync(int limit = 100)
    {
        await using var connection = await OpenConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT client_id, workspace_key, workspace_name, event_type, summary,
                   what_failed, what_fixed_it, related_files_json, source_model, created_utc, dirty_sync
            FROM episodic_memories
            WHERE dirty_sync = 1
            ORDER BY created_utc ASC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        var items = new List<EpisodicMemoryEntry>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            items.Add(ReadEpisodicMemory(reader));
        }
        return items;
    }

    public async Task MarkEpisodicMemoriesSyncedAsync(IEnumerable<string> clientIds)
    {
        await MarkTableSyncedAsync("episodic_memories", clientIds);
    }

    public async Task<IReadOnlyList<TaskCheckpointEntry>> GetDirtyCheckpointsAsync(int limit = 100)
    {
        await using var connection = await OpenConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT client_id, workspace_key, workspace_name, task_title, status,
                   completed_steps_json, remaining_steps_json, active_files_json,
                   notes, source_model, updated_utc, dirty_sync
            FROM task_checkpoints
            WHERE dirty_sync = 1
            ORDER BY updated_utc ASC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        var items = new List<TaskCheckpointEntry>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            items.Add(ReadTaskCheckpoint(reader));
        }
        return items;
    }

    public async Task MarkCheckpointsSyncedAsync(IEnumerable<string> clientIds)
    {
        await MarkTableSyncedAsync("task_checkpoints", clientIds);
    }

    private async Task MarkTableSyncedAsync(string tableName, IEnumerable<string> clientIds)
    {
        var ids = clientIds.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0)
        {
            return;
        }

        await using var connection = await OpenConnectionAsync();
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"UPDATE {tableName} SET dirty_sync = 0 WHERE client_id = $clientId;";
        var parameter = cmd.Parameters.Add("$clientId", SqliteType.Text);
        foreach (var id in ids)
        {
            parameter.Value = id;
            await cmd.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
    }

    private static SemanticMemoryEntry ReadSemanticMemory(SqliteDataReader reader)
    {
        var tagsJson = reader.GetString(6);
        var tags = JsonSerializer.Deserialize<string[]>(tagsJson) ?? [];
        var embeddingJson = reader.IsDBNull(9) ? null : reader.GetString(9);
        var embedding = embeddingJson is null ? null : JsonSerializer.Deserialize<float[]>(embeddingJson);
        return new SemanticMemoryEntry(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            tags,
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            embedding,
            DateTimeOffset.Parse(reader.GetString(10)),
            reader.GetInt32(11) != 0);
    }

    private static EpisodicMemoryEntry ReadEpisodicMemory(SqliteDataReader reader)
    {
        var filesJson = reader.GetString(7);
        var files = JsonSerializer.Deserialize<string[]>(filesJson) ?? [];
        return new EpisodicMemoryEntry(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            files,
            reader.IsDBNull(8) ? null : reader.GetString(8),
            DateTimeOffset.Parse(reader.GetString(9)),
            reader.GetInt32(10) != 0);
    }

    private static TaskCheckpointEntry ReadTaskCheckpoint(SqliteDataReader reader)
    {
        var completed = JsonSerializer.Deserialize<string[]>(reader.GetString(5)) ?? [];
        var remaining = JsonSerializer.Deserialize<string[]>(reader.GetString(6)) ?? [];
        var activeFiles = JsonSerializer.Deserialize<string[]>(reader.GetString(7)) ?? [];
        return new TaskCheckpointEntry(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            completed,
            remaining,
            activeFiles,
            reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            DateTimeOffset.Parse(reader.GetString(10)),
            reader.GetInt32(11) != 0);
    }

    private static string BuildFts5Query(string queryText)
    {
        if (string.IsNullOrWhiteSpace(queryText))
        {
            return string.Empty;
        }

        var tokens = new List<string>();
        var current = new StringBuilder();
        foreach (var ch in queryText)
        {
            if (char.IsLetterOrDigit(ch) || ch == '_')
            {
                current.Append(ch);
            }
            else if (current.Length > 0)
            {
                if (current.Length >= 2)
                {
                    tokens.Add(current.ToString());
                }
                current.Clear();
            }
        }
        if (current.Length >= 2)
        {
            tokens.Add(current.ToString());
        }

        var distinct = tokens.Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToArray();
        if (distinct.Length == 0)
        {
            return string.Empty;
        }
        return string.Join(" OR ", distinct.Select(token => $"\"{token}\""));
    }

    private static void ComputeFallbackLexicalRanks(
        IReadOnlyList<SemanticMemoryEntry> entries,
        string queryText,
        Dictionary<string, int> ranks,
        int limit)
    {
        var tokens = queryText
            .Split([' ', '\t', '\r', '\n', '.', ',', ':', ';'], StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (tokens.Length == 0)
        {
            return;
        }

        var matches = new List<(string ClientId, int Hits)>();
        foreach (var entry in entries)
        {
            var hits = 0;
            foreach (var token in tokens)
            {
                if (entry.Title.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                    entry.Content.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    hits++;
                }
            }
            if (hits > 0)
            {
                matches.Add((entry.ClientId, hits));
            }
        }

        var rank = 1;
        foreach (var match in matches.OrderByDescending(m => m.Hits).Take(limit))
        {
            ranks[match.ClientId] = rank++;
        }
    }

    private static double DotProduct(float[] a, float[] b)
    {
        var length = Math.Min(a.Length, b.Length);
        double sum = 0;
        for (var i = 0; i < length; i++)
        {
            sum += (double)a[i] * b[i];
        }
        return sum;
    }

    private async Task<SqliteConnection> OpenConnectionAsync()
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        return connection;
    }
}
