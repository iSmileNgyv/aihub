# Browser runner tools v1

The runner enrolls with kind `browser` and offers `browser.run_scenario` and `browser.inspect`.
Both accept `origin`, `run_id`, and `upload_key` in signed input. The local origin is the project's
assigned `http://localhost:<port>`. The platform station tunnel will supply the production origin.

- `browser.run_scenario` accepts YAML `source` and optional boolean `video` (default false). It emits
  `job.event` with kind `progress` and an additive `step` payload (`UiTestStepResult`). A completed
  scenario returns job success with an output containing the assertion result (`passed` or `failed`),
  `duration_ms`, `steps`, `console_errors`, `network_failures`, optional `error` and `video_blob_id`.
- `browser.inspect` accepts a relative `path` and returns `snapshot` and `screenshot_blob_id`.
  Navigation and subresources are limited to same-origin GET/HEAD. WebSockets are blocked.

Browser evidence uses the scoped upload capability `secrets.browser_evidence`. Send
`PUT /runner/v1/browser-artifacts/{run_id}/{upload_key}/{slot}` with a Bearer capability,
`image/jpeg` for a step index or `inspection`, and `video/webm` for `video`. Response: `{id}`.

An AI task may receive a short-lived read capability for a single attachment. Use
`GET /runner/v1/browser-task-evidence/{run_id}/{artifact_id}` with that Bearer capability.
General workspace evidence always uses the project-authorized API.

## Scenario example

Save this as `.aihub/ui-tests/home.yml` in the project repository. Use accessible roles and
names where the page exposes them, then exact text, then CSS for elements without either.

```yaml
name: Home page
start: /
steps:
  - action: expect_visible
    selector: {role: link, name: Home}
  - action: expect_url
    path: /
  - action: screenshot
```
