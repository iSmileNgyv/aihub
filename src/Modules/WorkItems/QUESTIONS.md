# WorkItems — open questions and deviations

- **Progress flows back by polling.** `ProgressSyncWorker` (every `WorkItems:ProgressInterval`, default 3 s) reads task status through
  `ITaskLauncher.ProgressAsync` (Tasks.Contracts) and pull requests through `ITaskPullRequests` (Repos.Contracts): task active -> a status in
  category `started`; pull request open -> system status `review` (category started); merged -> `done`. Tasks and Repos publish no integration events
  yet; when they do, replace the poll with handlers.
- **Auto-start runs as the item's reporter.** The scheduled Wolverine message (`StartScheduledWorkItem`, durable inbox, version-checked) starts the
  agent task as `reporter_id`, so the agent stays inside that user's permissions. Question: should it be the user who last edited the schedule?
- **Schedule times are UTC.** `RRULE` supports FREQ DAILY/WEEKLY/MONTHLY/YEARLY, INTERVAL, BYDAY, BYMONTHDAY, COUNT, UNTIL (no time zones, BYSETPOS, EXDATE).
  A one-off `starts_at` up to 1 minute in the past still fires immediately.
- **No SignalR yet.** `InboxSuggestionAdded` is not pushed (it belongs on `/hubs/tasks`, owned by Tasks); the web polls/refetches.
- **Comment attachments** are accepted but not stored (no blobs module yet); `attachments` is always `[]`.
- **Estimates/points** are gone: `estimate_points` is ignored, sprint `points_*` are 0; burndown counts items.
- **Added beyond the contract:** `GET /work-items/{id}/activity` (activity log, newest first).
- **Statuses:** the default six (Backlog, To do, In progress, Review, Done, Canceled) are seeded per tenant on first use. Custom statuses are visible
  to their creator only (`spaces.self`); a category name is accepted as `status_id` and means that category's default status.
- Inbox suggestions are created through `IInboxSuggestions` (WorkItems.Contracts); no module calls it yet (UI tests, preview and agents are not wired).

## Realtime and automatic suggestions (2026-11-27)

- `IInboxSuggestions.ReportAsync(InboxSuggestionReport)` (Contracts) de-duplicates by fingerprint (`InboxFingerprint.Create`) and rate-limits; a repeat bumps `occurrences`/`last_seen_at` only. Migration `InboxFingerprint`.
- New suggestions push `InboxSuggestionAdded` (`/hubs/tasks`, owner's user group) and a `Notification` (`/hubs/notifications`, event `inbox.suggestion` - additive to `NotificationSettings.events`). Notifications are not stored; `MarkRead` is accepted and ignored (client keeps read state).
- **Additive hub, not in SIGNALR.md:** `/hubs/work-items` (needs `work_items.read`, tenant group) pushes `WorkItemChanged {work_item_id, change, at}` for every committed work item change (EF interceptor, so scheduled starts and progress sync count too). Ids only: clients refetch over REST, which enforces access.
- Hub groups are tenant-prefixed (`RealtimeGroups`); the project group check happens at `SubscribeProject` only (revocation takes effect on reconnect).
