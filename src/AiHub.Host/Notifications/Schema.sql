create schema if not exists notifications_integration;
create table if not exists notifications_integration.outbox (
    id text primary key,
    event text not null,
    user_id text not null,
    tenant_id text,
    resource_id text not null,
    project_id text,
    outcome text,
    created_at timestamptz not null default now(),
    next_attempt_at timestamptz not null default now(),
    attempts integer not null default 0,
    state text not null default 'queued',
    error_code text
);
create index if not exists notification_outbox_due on notifications_integration.outbox (state, next_attempt_at);
create table if not exists notifications_integration.inbox (
    id text primary key,
    action_key text unique,
    user_id text not null,
    payload jsonb,
    reply jsonb,
    completed boolean not null default false,
    created_at timestamptz not null default now(),
    due_at timestamptz not null default now(),
    attempts integer not null default 0
);
create table if not exists notifications_integration.user_tenant (
    user_id text primary key,
    tenant_id text not null
);
create table if not exists notifications_integration.task_attachment (
    id text primary key,
    owner_id text not null,
    tenant_id text not null,
    callback_id text not null,
    source_id text not null,
    task_id text,
    name text not null,
    mime text not null,
    bytes bytea not null,
    created_at timestamptz not null default now(),
    unique (callback_id, source_id)
);
create index if not exists notification_task_attachments on notifications_integration.task_attachment (task_id);

-- Database triggers commit only IDs and safe outcome codes in the same transaction as
-- the source row, including state changes made by workers and EF ExecuteUpdate.
create or replace function notifications_integration.capture() returns trigger language plpgsql as $notify$
declare
    event_key text;
    origin_id text;
    owner_id text;
    tenant_id text;
    project_id text;
    outcome text;
    revision text := '';
    new_row jsonb := to_jsonb(NEW);
    old_row jsonb;
begin
    if TG_OP = 'UPDATE' then old_row := to_jsonb(OLD); end if;
    if TG_TABLE_SCHEMA = 'approvals' then
        if NEW."Status" <> 'pending' or TG_OP <> 'INSERT' then return NEW; end if;
        event_key := 'approval_needed';
        origin_id := NEW."Id";
        tenant_id := NEW."TenantId";
        select t."UserId", t."ProjectId" into owner_id, project_id from tasks.tasks t
        where t."TenantId" = NEW."TenantId" and t."Id" = NEW."TaskId";
    elsif TG_TABLE_SCHEMA = 'tasks' then
        if NEW."Status" not in ('Succeeded', 'Failed') or old_row ->> 'Status' is not distinct from NEW."Status"
            then return NEW; end if;
        event_key := case NEW."Status" when 'Succeeded' then 'task_finished' else 'task_failed' end;
        origin_id := NEW."Id";
        owner_id := NEW."UserId";
        tenant_id := NEW."TenantId";
        project_id := NEW."ProjectId";
        revision := NEW."Attempt"::text;
    elsif TG_TABLE_SCHEMA = 'repos' then
        if NEW.state <> 'open' or (TG_OP = 'UPDATE' and not
            (old_row ->> 'changes_requested' = 'true' and new_row ->> 'changes_requested' = 'false'))
            then return NEW; end if;
        event_key := 'pr_ready';
        origin_id := NEW.id;
        tenant_id := NEW.tenant_id;
        project_id := NEW.project_id;
        if TG_OP = 'UPDATE' then revision := txid_current()::text; end if;
        if NEW.opened_by_type = 'user' then owner_id := NEW.opened_by_id; end if;
        if owner_id is null and NEW.task_id is not null then
            select t."UserId" into owner_id from tasks.tasks t
            where t."TenantId" = NEW.tenant_id and t."Id" = NEW.task_id;
        end if;
    elsif TG_TABLE_SCHEMA = 'deploy' then
        if NEW.status not in ('succeeded', 'failed', 'cancelled', 'canceled') or
            old_row ->> 'status' is not distinct from NEW.status then return NEW; end if;
        event_key := 'deploy_result';
        origin_id := NEW.id;
        if NEW.triggered_by like 'auto:merge:%' then
            select case when p.opened_by_type = 'user' then p.opened_by_id else t."UserId" end
            into owner_id from repos.pull_requests p
            left join tasks.tasks t on p.tenant_id = t."TenantId" and p.task_id = t."Id"
            where p.id = substr(NEW.triggered_by, 12) and p.tenant_id = NEW.tenant_id;
        else
            owner_id := nullif(NEW.triggered_by, 'system');
        end if;
        tenant_id := NEW.tenant_id;
        project_id := NEW.project_id;
        outcome := NEW.status;
    elsif TG_TABLE_NAME = 'suggestions' then
        event_key := 'inbox_suggestion';
        origin_id := NEW.id;
        owner_id := NEW.owner_id;
        tenant_id := NEW.tenant_id;
        project_id := NEW.project_id;
    elsif TG_TABLE_NAME = 'activity' then
        if NEW.kind not in ('auto_started', 'auto_start_failed') then return NEW; end if;
        event_key := 'scheduled_auto_start';
        origin_id := NEW.work_item_id;
        tenant_id := NEW.tenant_id;
        outcome := NEW.kind;
        revision := NEW.id;
        select w.reporter_id, w.project_id into owner_id, project_id from work_items.work_items w
        where w.tenant_id = NEW.tenant_id and w.id = NEW.work_item_id;
    end if;
    if owner_id is not null then
        insert into notifications_integration.outbox (id, event, user_id, tenant_id, resource_id, project_id, outcome)
        values (concat_ws(':', event_key, origin_id, revision), event_key, owner_id, tenant_id, origin_id, project_id, outcome)
        on conflict do nothing;
    end if;
    return NEW;
end
$notify$;
create or replace trigger notification_approval after insert on approvals.approvals
    for each row execute function notifications_integration.capture();
create or replace trigger notification_task after update of "Status" on tasks.tasks
    for each row execute function notifications_integration.capture();
create or replace trigger notification_pr after insert or update of changes_requested on repos.pull_requests
    for each row execute function notifications_integration.capture();
create or replace trigger notification_deploy after insert or update of status on deploy.deployments
    for each row execute function notifications_integration.capture();
create or replace trigger notification_inbox after insert on work_items.suggestions
    for each row execute function notifications_integration.capture();
create or replace trigger notification_start after insert on work_items.activity
    for each row execute function notifications_integration.capture();
create table if not exists notifications_integration.result_file (
    notice_id text not null references notifications_integration.outbox(id) on delete cascade,
    part int not null,
    digest text not null,
    name text not null,
    mime text not null,
    bytes bytea not null,
    attachment_id text,
    primary key (notice_id, part)
);
