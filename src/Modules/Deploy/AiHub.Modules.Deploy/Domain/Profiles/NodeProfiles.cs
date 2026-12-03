using AiHub.Modules.Projects.Contracts;

namespace AiHub.Modules.Deploy.Domain;

internal abstract class JavaScriptProfile : ProductionProfile
{
    protected const string Install = "if [ -f package-lock.json ] || [ -f npm-shrinkwrap.json ]; then npm ci --include=dev; else npm install --include=dev --no-package-lock; fi";
    protected static readonly ProfileCheck Package = new("missing_package_json", "test -f package.json", "Add package.json in the app directory.");
    protected static readonly ProfileCheck BuildScript = new("missing_build_script", """grep -Eq '"build"[[:space:]]*:[[:space:]]*"[^"]+' package.json""", "Add a production build script to package.json.");
    protected static string NodeImage(DeployApp app) => $"node:{Version(app, "node", "22")}-alpine";

    protected static string NodeRuntime(DeployApp app, string command) => $"""
        FROM {NodeImage(app)}
        WORKDIR /app
        COPY --from=build --chown=node:node /out/ ./
        ENV NODE_ENV=production
        USER node
        CMD {command}
        """;

    protected static string StaticRuntime(int port) => $$"""
        FROM caddy:2-alpine
        COPY --from=build /out/ /srv/
        RUN printf '%s\n' '{' '  admin off' '}' ':{{port}} {' '  root * /srv' '  try_files {path} /index.html' '  file_server' '}' > /etc/caddy/Caddyfile
        """;
}

internal sealed class NodeProfile : JavaScriptProfile
{
    private const string Entry = """
        const p = require("./package.json"); const fs = require("node:fs"); const start = p.scripts?.start;
        if (start && /^node +[\w./@=-]+(?: +[\w./@=-]+)*$/.test(start)) fs.writeFileSync("/entry", start);
        else if (!start) { const file = [p.main, "server.js", "index.js", "app.js"].find(f => f && /^[\w./-]+$/.test(f) && fs.existsSync(f)); if (!file) process.exit(1); fs.writeFileSync("/entry", "node " + file); }
        else process.exit(1);
        """;

    public override AppPlan Plan(DeployApp app, YamlApp? yaml, bool test)
    {
        var run = Command(yaml, "run");
        var entry = run is not null && run.StartsWith("node ", StringComparison.Ordinal)
            ? "printf '%s' " + Sh.Quote(run) + " > /entry"
            : "node -e " + Sh.Quote(Entry.Replace("\n", " ", StringComparison.Ordinal));
        var build = Command(yaml, "build") ?? "npm run build --if-present";
        // The detector generates npm run build even when the script is optional for plain Node.
        if (build == "npm run build")
        {
            build = "npm run build --if-present";
        }

        return Recipe(app, yaml, Port(app, yaml, 3000), NodeImage(app), Install,
            $"{build} && {entry} && npm prune --omit=dev && mkdir /out && cp -a . /out/ && mv /entry /out/.aihub-start",
            NodeRuntime(app, """["sh", "-c", "exec sh -c \"exec $(cat .aihub-start)\""]"""),
            [Package, new("missing_node_entry",
                """test -f server.js || test -f index.js || test -f app.js || grep -Eq '"(start|main)"[[:space:]]*:[[:space:]]*"' package.json""" +
                (run?.StartsWith("node ", StringComparison.Ordinal) == true ? " || true" : ""),
                "Set a production Node entry point in package.json or aihub.yaml.")], test);
    }
}

internal sealed class NextProfile : JavaScriptProfile
{
    public override AppPlan Plan(DeployApp app, YamlApp? yaml, bool test) =>
        Recipe(app, yaml, Port(app, yaml, 3000), NodeImage(app), Install,
            "node_modules/.bin/next build && npm prune --omit=dev && mkdir /out && cp -a . /out/",
            NodeRuntime(app, """["./node_modules/.bin/next", "start", "--hostname", "0.0.0.0"]"""),
            [Package, BuildScript], test);
}

internal sealed class ViteProfile : JavaScriptProfile
{
    public override AppPlan Plan(DeployApp app, YamlApp? yaml, bool test)
    {
        var port = Port(app, yaml, 3000);
        return Recipe(app, yaml, port, NodeImage(app), Install,
            (Command(yaml, "build") ?? "npm run build") + " && test -f dist/index.html && mv dist /out",
            StaticRuntime(port), [Package, BuildScript], test);
    }
}

internal sealed class AngularProfile : JavaScriptProfile
{
    public override AppPlan Plan(DeployApp app, YamlApp? yaml, bool test)
    {
        var port = Port(app, yaml, 4200);
        return Recipe(app, yaml, port, NodeImage(app), Install,
            (Command(yaml, "build") ?? "npm run build") + " && index=$(find dist -name index.html | sort | head -n 1) && test -n \"$index\" && cp -a \"$(dirname \"$index\")\" /out",
            StaticRuntime(port), [Package, BuildScript, new("missing_angular_config", "test -f angular.json", "Add the Angular workspace configuration.")], test);
    }
}
