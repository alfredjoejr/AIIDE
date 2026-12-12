-- AIIDE 4-Layer Model-Agnostic Memory Architecture
-- Provision prefixed tables, RLS policies, indexes, and hybrid RRF search RPC.

create extension if not exists vector with schema extensions;

-- Layer 3: Semantic Memory (facts, preferences, architecture decisions, conventions)
create table if not exists public.aiide_semantic_memories (
    id bigint generated always as identity primary key,
    client_id text not null,
    user_id uuid not null default auth.uid() references auth.users(id) on delete cascade,
    workspace_key text not null,
    workspace_name text not null default '',
    category text not null default 'fact' check (category in ('fact', 'preference', 'architecture', 'convention')),
    title text not null,
    content text not null,
    tags text[] not null default '{}',
    source_model text,
    embedding_model text,
    embedding extensions.vector(1024),
    fts tsvector generated always as (to_tsvector('english', coalesce(title, '') || ' ' || coalesce(content, ''))) stored,
    created_at timestamptz not null default now(),
    updated_at timestamptz not null default now(),
    constraint aiide_semantic_memories_user_client_unique unique (user_id, client_id)
);

create index if not exists aiide_semantic_memories_user_ws_idx
    on public.aiide_semantic_memories (user_id, workspace_key, updated_at desc);

create index if not exists aiide_semantic_memories_fts_idx
    on public.aiide_semantic_memories using gin (fts);

create index if not exists aiide_semantic_memories_embedding_idx
    on public.aiide_semantic_memories using hnsw (embedding extensions.vector_ip_ops);

-- Layer 4a: Episodic Memory (task traces, failures, fixes, applied/discarded edits)
create table if not exists public.aiide_episodic_memories (
    id bigint generated always as identity primary key,
    client_id text not null,
    user_id uuid not null default auth.uid() references auth.users(id) on delete cascade,
    workspace_key text not null,
    workspace_name text not null default '',
    event_type text not null check (event_type in ('task_outcome', 'error_fix', 'edit_applied', 'edit_discarded', 'command_failure', 'compaction')),
    summary text not null,
    what_failed text,
    what_fixed_it text,
    related_files text[] not null default '{}',
    source_model text,
    fts tsvector generated always as (to_tsvector('english', coalesce(summary, '') || ' ' || coalesce(what_failed, '') || ' ' || coalesce(what_fixed_it, ''))) stored,
    created_at timestamptz not null default now(),
    constraint aiide_episodic_memories_user_client_unique unique (user_id, client_id)
);

create index if not exists aiide_episodic_memories_user_ws_idx
    on public.aiide_episodic_memories (user_id, workspace_key, created_at desc);

create index if not exists aiide_episodic_memories_fts_idx
    on public.aiide_episodic_memories using gin (fts);

-- Layer 4b: Task Checkpoints (resumable mid-task workflow state across models/sessions)
create table if not exists public.aiide_task_checkpoints (
    id bigint generated always as identity primary key,
    client_id text not null,
    user_id uuid not null default auth.uid() references auth.users(id) on delete cascade,
    workspace_key text not null,
    workspace_name text not null default '',
    task_title text not null,
    status text not null default 'in_progress' check (status in ('in_progress', 'paused', 'completed', 'abandoned')),
    completed_steps jsonb not null default '[]'::jsonb,
    remaining_steps jsonb not null default '[]'::jsonb,
    active_files text[] not null default '{}',
    notes text not null default '',
    source_model text,
    updated_at timestamptz not null default now(),
    constraint aiide_task_checkpoints_user_client_unique unique (user_id, client_id)
);

create index if not exists aiide_task_checkpoints_user_ws_status_idx
    on public.aiide_task_checkpoints (user_id, workspace_key, status, updated_at desc);

-- Row-Level Security
alter table public.aiide_semantic_memories enable row level security;
alter table public.aiide_episodic_memories enable row level security;
alter table public.aiide_task_checkpoints enable row level security;

-- aiide_semantic_memories policies
drop policy if exists "aiide_semantic_memories_select_own" on public.aiide_semantic_memories;
create policy "aiide_semantic_memories_select_own"
    on public.aiide_semantic_memories for select
    to authenticated
    using ((select auth.uid()) = user_id);

drop policy if exists "aiide_semantic_memories_insert_own" on public.aiide_semantic_memories;
create policy "aiide_semantic_memories_insert_own"
    on public.aiide_semantic_memories for insert
    to authenticated
    with check ((select auth.uid()) = user_id);

drop policy if exists "aiide_semantic_memories_update_own" on public.aiide_semantic_memories;
create policy "aiide_semantic_memories_update_own"
    on public.aiide_semantic_memories for update
    to authenticated
    using ((select auth.uid()) = user_id)
    with check ((select auth.uid()) = user_id);

drop policy if exists "aiide_semantic_memories_delete_own" on public.aiide_semantic_memories;
create policy "aiide_semantic_memories_delete_own"
    on public.aiide_semantic_memories for delete
    to authenticated
    using ((select auth.uid()) = user_id);

-- aiide_episodic_memories policies
drop policy if exists "aiide_episodic_memories_select_own" on public.aiide_episodic_memories;
create policy "aiide_episodic_memories_select_own"
    on public.aiide_episodic_memories for select
    to authenticated
    using ((select auth.uid()) = user_id);

drop policy if exists "aiide_episodic_memories_insert_own" on public.aiide_episodic_memories;
create policy "aiide_episodic_memories_insert_own"
    on public.aiide_episodic_memories for insert
    to authenticated
    with check ((select auth.uid()) = user_id);

drop policy if exists "aiide_episodic_memories_update_own" on public.aiide_episodic_memories;
create policy "aiide_episodic_memories_update_own"
    on public.aiide_episodic_memories for update
    to authenticated
    using ((select auth.uid()) = user_id)
    with check ((select auth.uid()) = user_id);

drop policy if exists "aiide_episodic_memories_delete_own" on public.aiide_episodic_memories;
create policy "aiide_episodic_memories_delete_own"
    on public.aiide_episodic_memories for delete
    to authenticated
    using ((select auth.uid()) = user_id);

-- aiide_task_checkpoints policies
drop policy if exists "aiide_task_checkpoints_select_own" on public.aiide_task_checkpoints;
create policy "aiide_task_checkpoints_select_own"
    on public.aiide_task_checkpoints for select
    to authenticated
    using ((select auth.uid()) = user_id);

drop policy if exists "aiide_task_checkpoints_insert_own" on public.aiide_task_checkpoints;
create policy "aiide_task_checkpoints_insert_own"
    on public.aiide_task_checkpoints for insert
    to authenticated
    with check ((select auth.uid()) = user_id);

drop policy if exists "aiide_task_checkpoints_update_own" on public.aiide_task_checkpoints;
create policy "aiide_task_checkpoints_update_own"
    on public.aiide_task_checkpoints for update
    to authenticated
    using ((select auth.uid()) = user_id)
    with check ((select auth.uid()) = user_id);

drop policy if exists "aiide_task_checkpoints_delete_own" on public.aiide_task_checkpoints;
create policy "aiide_task_checkpoints_delete_own"
    on public.aiide_task_checkpoints for delete
    to authenticated
    using ((select auth.uid()) = user_id);

-- Least-privilege grants
revoke all on public.aiide_semantic_memories from anon;
revoke all on public.aiide_episodic_memories from anon;
revoke all on public.aiide_task_checkpoints from anon;

grant select, insert, update, delete on public.aiide_semantic_memories to authenticated;
grant select, insert, update, delete on public.aiide_episodic_memories to authenticated;
grant select, insert, update, delete on public.aiide_task_checkpoints to authenticated;

grant usage, select on sequence public.aiide_semantic_memories_id_seq to authenticated;
grant usage, select on sequence public.aiide_episodic_memories_id_seq to authenticated;
grant usage, select on sequence public.aiide_task_checkpoints_id_seq to authenticated;

-- Hybrid RRF Search RPC (tsvector + pgvector)
create or replace function public.aiide_hybrid_search_memories(
    p_workspace_key text,
    p_query_text text,
    p_query_embedding extensions.vector(1024) default null,
    p_embedding_model text default null,
    p_match_count int default 8,
    p_full_text_weight float default 1.0,
    p_semantic_weight float default 1.0,
    p_rrf_k int default 50
)
returns table (
    client_id text,
    workspace_key text,
    workspace_name text,
    category text,
    title text,
    content text,
    tags text[],
    source_model text,
    updated_at timestamptz,
    rrf_score float
)
language sql
stable
security invoker
set search_path = ''
as $$
with full_text as (
    select
        m.id,
        row_number() over (
            order by pg_catalog.ts_rank_cd(m.fts, pg_catalog.websearch_to_tsquery('english', p_query_text)) desc
        ) as rank_ix
    from public.aiide_semantic_memories m
    where
        m.user_id = (select auth.uid())
        and m.workspace_key in (p_workspace_key, 'global')
        and coalesce(pg_catalog.btrim(p_query_text), '') <> ''
        and m.fts @@ pg_catalog.websearch_to_tsquery('english', p_query_text)
    order by rank_ix
    limit least(greatest(p_match_count, 1), 30) * 2
),
semantic as (
    select
        m.id,
        row_number() over (
            order by m.embedding operator(extensions.<#>) p_query_embedding
        ) as rank_ix
    from public.aiide_semantic_memories m
    where
        p_query_embedding is not null
        and m.user_id = (select auth.uid())
        and m.workspace_key in (p_workspace_key, 'global')
        and m.embedding is not null
        and (p_embedding_model is null or m.embedding_model = p_embedding_model)
    order by rank_ix
    limit least(greatest(p_match_count, 1), 30) * 2
)
select
    m.client_id,
    m.workspace_key,
    m.workspace_name,
    m.category,
    m.title,
    m.content,
    m.tags,
    m.source_model,
    m.updated_at,
    (
        coalesce(1.0 / (p_rrf_k + full_text.rank_ix), 0.0) * p_full_text_weight +
        coalesce(1.0 / (p_rrf_k + semantic.rank_ix), 0.0) * p_semantic_weight
    )::float as rrf_score
from full_text
full outer join semantic on full_text.id = semantic.id
join public.aiide_semantic_memories m on coalesce(full_text.id, semantic.id) = m.id
order by rrf_score desc, m.updated_at desc
limit least(greatest(p_match_count, 1), 30);
$$;

revoke execute on function public.aiide_hybrid_search_memories(text, text, extensions.vector, text, int, float, float, int) from public, anon;
grant execute on function public.aiide_hybrid_search_memories(text, text, extensions.vector, text, int, float, float, int) to authenticated;
