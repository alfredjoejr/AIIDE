# AIIDE

AIIDE is a Windows-first desktop IDE shell built with WinUI 3 and C#. The editor uses Monaco hosted in WebView2, while workspace, process, and memory operations stay in the .NET layer.

## Prerequisites

- Windows 10 version 2004 (build 19041) or later
- .NET 10 SDK
- Node.js 20 or later
- Microsoft Edge WebView2 Runtime

## Run

```powershell
.\run.ps1
```

The script installs JavaScript dependencies and prepares Monaco assets when needed, then builds and starts the desktop app (`src/AIIDE/AIIDE.csproj`). Use `.\run.ps1 -Configuration Release` for a Release build, or `dotnet build` from the root directory via `AIIDE.sln`.

Open a folder to browse and edit text files. Use the Explorer `+` button to create a file; its language label and icon preview update as you type an extension such as `.java`. Select an editor tab and press `Ctrl+S` to save. The bottom panel runs one non-interactive PowerShell command at a time in the open workspace.

## Project Structure

```text
AIIDE/
├── AIIDE.sln                                  # Root .NET solution
├── package.json                               # Monaco editor npm dependency & copy script
├── run.ps1                                    # Dev bootstrapper & launcher
├── scripts/
│   └── copy-monaco.mjs                        # Copies Monaco assets to src/AIIDE/WebAssets/vs
├── supabase/
│   └── migrations/
│       └── 20261212000000_aiide_memory_layers.sql
└── src/
    └── AIIDE/
        ├── AIIDE.csproj                       # WinUI 3 / .NET 10 project
        ├── App.xaml / App.xaml.cs             # Application entry point
        ├── GlobalUsings.cs                    # Internal sub-namespace usings
        ├── Agent/                             # LLM client & coding agent loop
        ├── Configuration/                     # Settings & Windows DPAPI secret storage
        ├── Memory/                            # SQLite store, project rules loader, Supabase client
        ├── Models/                            # Shared domain records & UI view models
        ├── Views/                             # MainWindow XAML, shell logic, and AI panel logic
        ├── WebAssets/                         # Monaco host HTML/CSS/JS
        └── Workspace/                         # File language catalog, repo identity, workspace tools
```

## AI Builder & 4-Layer Model-Agnostic Memory

Open **AI Builder → Settings** to configure your OpenAI-compatible inference endpoint, chat model, optional embedding model, and API key (defaults use NVIDIA's endpoint and `nvidia/nemotron-3-ultra-550b-a55b`). Because all memory lives in AIIDE's storage layer rather than inside a single model provider, you can switch models at any time (for example NVIDIA NIM, DeepSeek, Kimi, or local OpenAI-compatible servers like Ollama/Qwen) and every session reads from the exact same project memory.

### Connect a Google Colab model

For a guided remote setup, [open the AIIDE Colab + Ollama starter notebook in Google Colab](https://colab.research.google.com/github/alfredjoejr/AIIDE/blob/main/docs/AIIDE-Colab-Ollama.ipynb) or view its [source in this repository](docs/AIIDE-Colab-Ollama.ipynb). It starts Ollama with `qwen2.5-coder:7b`, exposes an OpenAI-compatible API through ngrok, and places a Bearer-token gateway in front of the tunnel. In AIIDE Settings, paste the notebook's HTTPS base URL (ending in `/v1`), model name, and generated access token, then click **Test Connection**. The notebook runtime must remain active; its ngrok URL generally changes when you start a new runtime.

The notebook asks for your ngrok authtoken privately and generates a separate AIIDE access token. Treat both tokens and the tunnel URL as private, and stop the Colab runtime when finished. This path uses Ollama's OpenAI-compatible chat-completions API; tool calling depends on the selected model and server compatibility.

AIIDE implements four persistent memory layers:

1. **Working Memory (Single Session)**: Injects active tab snippet, open tab list, and recent terminal output on every turn, and compacts older turns into a rolling SQLite summary (`conversation_summaries`) when the context budget fills.
2. **Project Rules (Permanent per Repo)**: Automatically discovers and loads repository Markdown rule files (`AGENTS.md`, `.rules`, `.aiide/rules.md`) alongside editable workspace notes stored in SQLite.
3. **Semantic Memory (Cross-Session)**: Stores durable facts, preferences, architectural decisions, and conventions in SQLite (`FTS5` + optional vector embeddings) and syncs with Supabase Postgres (`public.aiide_semantic_memories`) using `pgvector` + `tsvector` Reciprocal Rank Fusion (RRF) hybrid search (`public.aiide_hybrid_search_memories`).
4. **Episodic Memory & Checkpoints (Cross-Session)**: Automatically logs applied/discarded AI edits and failed terminal commands, allows the agent to record error-fix traces and resumable multi-step checkpoints, and syncs with Supabase (`public.aiide_episodic_memories`, `public.aiide_task_checkpoints`).

### Storage, Hybrid Search & Security

- **Local-First SQLite**: Conversations, rolling summaries, project notes, semantic memories, episodic traces, checkpoints, and pending edits are stored locally in `%LOCALAPPDATA%\AIIDE\ai-memory.db`.
- **Optional Supabase Cloud Sync & Auth**: Sign in with email/password in **AI Builder → Settings** to sync Layers 3 and 4 across machines with Row-Level Security (`auth.uid() = user_id`). Schema migrations live in [20261212000000_aiide_memory_layers.sql](supabase/migrations/20261212000000_aiide_memory_layers.sql).
- **Secrets Protection**: API keys and Supabase auth tokens are encrypted per Windows user using DPAPI (`ProtectedData`) and are never written to `ai-settings.json` or SQLite.
- **Codebase as Ground Truth**: The agent indexes workspace files lexically (with symbol-definition boosting) and reads files or line ranges on demand (`list_workspace_files`, `search_workspace`, `read_workspace_file`). Edits are always created as reviewable proposals (`propose_file_edit`) and are never written until you review and apply them in the UI.
