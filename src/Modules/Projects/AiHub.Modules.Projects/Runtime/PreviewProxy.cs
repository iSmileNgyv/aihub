namespace AiHub.Modules.Projects.Runtime;

/// <summary>
/// The dev preview's console bridge. The preview iframe is cross-origin, so the web app cannot read its console; instead a tiny
/// nginx sidecar sits in front of the preview app (on the published preview port) and injects <c>/__aihub/preview.js</c> into HTML
/// responses. The script posts <c>window.onerror</c>, <c>unhandledrejection</c> and <c>console.error</c> to the parent window.
/// Only the generated dev compose file uses it: the project's own code, config and production/staging deploys are never touched.
/// </summary>
internal static class PreviewProxy
{
    /// <summary>Compose service name; reserved so a project app cannot take it.</summary>
    public const string Service = "aihub-preview";

    /// <summary>Directory (relative to the worktree) mounted as the sidecar's <c>/etc/nginx/conf.d</c>.</summary>
    public const string Directory = ".aihub/preview-proxy";
    public const string ConfigPath = Directory + "/default.conf";
    public const string ScriptPath = Directory + "/preview.js";
    public const string ScriptUrl = "/__aihub/preview.js";
    public const string Image = "nginx:1.27-alpine";

    /// <summary>nginx config: proxy (with websockets for HMR) to the app, served script, script tag injected into HTML.</summary>
    public static string Config(string app, int port) => $$"""
        map $http_upgrade $aihub_connection { default upgrade; '' close; }

        server {
            listen {{port}};
            resolver 127.0.0.11 valid=2s ipv6=off;

            location = {{ScriptUrl}} {
                alias /etc/nginx/conf.d/preview.js;
                default_type application/javascript;
                add_header Cache-Control "no-store";
            }

            location / {
                set $aihub_upstream {{app}}:{{port}};
                proxy_pass http://$aihub_upstream;
                proxy_http_version 1.1;
                proxy_set_header Host $http_host;
                proxy_set_header X-Forwarded-For $remote_addr;
                proxy_set_header Upgrade $http_upgrade;
                proxy_set_header Connection $aihub_connection;
                proxy_set_header Accept-Encoding "";
                proxy_read_timeout 1h;
                sub_filter_once on;
                sub_filter '<head>' '<head><script src="{{ScriptUrl}}"></script>';
                sub_filter '</head>' '<script src="{{ScriptUrl}}"></script></head>';
            }
        }
        """;

    /// <summary>The reporter. Idempotent (the tag may be injected twice), de-duplicates and caps what it sends, never throws into the page.</summary>
    public const string Script = """
        (function () {
          if (window.__aihubPreviewReporter || window.parent === window) return;
          window.__aihubPreviewReporter = true;
          var seen = {}, sent = 0;
          function post(text, filename, stack) {
            try {
              text = String(text == null ? "" : text).slice(0, 4000);
              if (!text.trim() || sent >= 50) return;
              var key = text + "|" + (filename || "");
              if (seen[key]) return;
              seen[key] = true; sent++;
              var message = { source: "aihub-preview", kind: "error", text: text };
              if (filename) message.filename = String(filename).slice(0, 1000);
              if (stack) message.stack = String(stack).slice(0, 8000);
              window.parent.postMessage(message, "*");
            } catch (e) { /* the page must never break because of the reporter */ }
          }
          function describe(value) {
            if (value && typeof value === "object" && (value.name || value.message)) return (value.name ? value.name + ": " : "") + (value.message || "");
            try { return typeof value === "string" ? value : JSON.stringify(value); } catch (e) { return String(value); }
          }
          window.addEventListener("error", function (event) {
            if (event.target && event.target !== window) return;
            var where = event.filename ? event.filename + ":" + event.lineno + ":" + event.colno : undefined;
            post(event.error ? describe(event.error) : event.message, where, event.error && event.error.stack);
          });
          window.addEventListener("unhandledrejection", function (event) {
            post("Unhandled promise rejection: " + describe(event.reason), undefined, event.reason && event.reason.stack);
          });
          var original = console.error;
          console.error = function () {
            try { post(Array.prototype.map.call(arguments, describe).join(" ")); } catch (e) { /* ignore */ }
            return original.apply(this, arguments);
          };
        })();
        """;
}
