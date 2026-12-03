using AiHub.Modules.Projects.Detection;
using AiHub.Modules.Projects.Features.Detection;
using AiHub.Modules.Projects.Runtime;

namespace AiHub.Modules.Projects.Tests;

public sealed class DetectionTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);

    private static RepoSnapshot Repo(Dictionary<string, string> files, params string[] extraPaths) =>
        new(files.Keys.Concat(extraPaths).Select(x => (x, false)), files);

    private static DetectionResult Detect(Dictionary<string, string> files, params string[] extraPaths)
    {
        var tree = new RepoSnapshot(files.Keys.Concat(extraPaths).Select(x => (x, false)));
        var wanted = DetectionEngine.PlanReads(tree);
        var read = files.Where(x => wanted.Contains(x.Key)).ToDictionary(x => x.Key, x => x.Value);
        return DetectionEngine.Run(tree.WithContents(read), Now);
    }

    public sealed record StackCase(string Name, Dictionary<string, string> Files, string StackId, string Role, string Path, int Port, string? RuntimeKey = null, string? RuntimeValue = null);

    public static TheoryData<string> CaseNames => new(Cases.Select(x => x.Name));

    private static readonly StackCase[] Cases =
    [
        new("angular", new() { ["angular.json"] = "{}", ["package.json"] = "{}", [".nvmrc"] = "v22.1.0" }, "angular", "frontend", ".", 4200, "node", "22"),
        new("vite-react", new() { ["web/package.json"] = """{"devDependencies":{"vite":"^6"},"dependencies":{"react":"^19"}}""" }, "vite-react", "frontend", "web", 5173),
        new("vite-vue", new() { ["package.json"] = """{"devDependencies":{"vite":"^6","vue":"^3"}}""", [".node-version"] = "20" }, "vite-vue", "frontend", ".", 5173, "node", "20"),
        new("next", new() { ["site/package.json"] = """{"dependencies":{"next":"15","react":"19"},"engines":{"node":">=20.9"}}""" }, "nextjs", "frontend", "site", 3000, "node", "20"),
        new("express", new() { ["api/package.json"] = """{"dependencies":{"express":"^4"}}""", ["api/.env"] = "PORT=4000\n" }, "node", "backend", "api", 4000),
        new("rust-axum", new() { ["backend/Cargo.toml"] = "[package]\nname=\"x\"\n[dependencies]\naxum = \"0.8\"\n", ["backend/src/main.rs"] = "fn main() {}", ["backend/rust-toolchain.toml"] = "[toolchain]\nchannel = \"1.88\"\n" }, "rust", "backend", "backend", 8080, "rust", "1.88"),
        new("spring-gradle", new() { ["svc/build.gradle.kts"] = "plugins { id(\"org.springframework.boot\") }\njava { toolchain { languageVersion = JavaLanguageVersion.of(21) } }\n" }, "spring", "backend", "svc", 8080, "java", "21"),
        new("spring-maven", new() { ["pom.xml"] = "<project><parent>spring-boot-starter-parent</parent><properties><java.version>17</java.version></properties></project>" }, "spring", "backend", ".", 8080, "java", "17"),
        new("dotnet", new() { ["src/Api/Api.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>", ["global.json"] = "{\"sdk\":{\"version\":\"10.0.404\"}}" }, "dotnet-web", "backend", "src/Api", 5000, "dotnet", "10.0"),
        new("laravel", new() { ["app/composer.json"] = "{\"require\":{\"php\":\"^8.3\",\"laravel/framework\":\"^12\"}}", ["app/artisan"] = "" }, "laravel", "backend", "app", 8000, "php", "8.3"),
        new("go", new() { ["go/go.mod"] = "module x\n\ngo 1.23\n", ["go/main.go"] = "package main" }, "go", "backend", "go", 8080, "go", "1.23"),
        new("fastapi", new() { ["py/requirements.txt"] = "fastapi==0.115\nuvicorn\n", ["py/.python-version"] = "3.12.1" }, "python", "backend", "py", 8000, "python", "3.12"),
        new("flask", new() { ["pyproject.toml"] = "[project]\ndependencies = [\"flask>=3\"]\nrequires-python = \">=3.11\"" }, "python", "backend", ".", 5000, "python", "3.11"),
    ];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Detects_each_stack(string name)
    {
        var item = Cases.Single(x => x.Name == name);
        var result = Detect(item.Files);
        var app = Assert.Single(result.Services, x => x.Kind == "app");
        Assert.Equal(item.StackId, app.StackId);
        Assert.Equal(item.Role, app.Role);
        Assert.Equal(item.Path, app.Path);
        Assert.Equal(item.Port, app.Port);
        Assert.False(app.NeedsInput);
        Assert.Equal("detector", app.Source);
        if (item.RuntimeKey is not null)
        {
            Assert.Equal(item.RuntimeValue, app.Runtime![item.RuntimeKey]);
        }
    }

    [Fact]
    public void Two_stacks_in_folders_with_a_database_from_env()
    {
        var result = Detect(new()
        {
            ["frontend/angular.json"] = "{}",
            ["frontend/package.json"] = "{}",
            ["backend/Cargo.toml"] = "[package]\nname=\"a\"\n[dependencies]\nactix-web=\"4\"\n", ["backend/src/main.rs"] = "fn main() {}",
            ["backend/.env"] = "DATABASE_URL=postgres://user:secret@localhost:5432/app\nREDIS_URL=redis://localhost\n",
        });
        Assert.Equal("done", result.Status);
        Assert.Equal(["angular", "rust", "postgres", "redis"], result.Services.Select(x => x.StackId));
        Assert.Equal("frontend", result.Services[0].Name);
        Assert.Equal("postgres:16", result.Services.Single(x => x.StackId == "postgres").Image);
        Assert.DoesNotContain(result.Log, x => x.Message.Contains("secret", StringComparison.Ordinal));
        Assert.Contains(result.Log, x => x.Path == "backend/.env" && x.Message.Contains("postgres", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Host=localhost;Database=app;Username=u;Password=p", "postgres")]
    [InlineData("Server=db;Database=app;User Id=sa;Password=p", "mssql")]
    [InlineData("jdbc:mysql://localhost:3306/app", "mysql")]
    [InlineData("DB_CONNECTION=pgsql", "postgres")]
    [InlineData("DB_CONNECTION=sqlsrv", "mssql")]
    [InlineData("REDIS_HOST=127.0.0.1", "redis")]
    public void Detects_databases_from_connection_styles(string line, string engine)
    {
        var repo = Repo(new() { ["x/.env"] = line });
        Assert.Equal(engine, Assert.Single(DatabaseDetector.Detect(repo)).Engine);
    }

    [Fact]
    public void Existing_aihub_yaml_wins_over_detectors_and_compose()
    {
        var result = Detect(new()
        {
            ["aihub.yaml"] = "version: 1\nname: demo\napps:\n  - { name: site, path: web, type: web, stack: nextjs, port: 3100 }\nservices:\n  - { name: db, kind: postgres, version: \"17\" }\n",
            ["web/package.json"] = """{"dependencies":{"next":"15"}}""",
            ["docker-compose.yml"] = "services:\n  other:\n    build: ./other\n",
            ["angular.json"] = "{}",
        });
        Assert.Equal("done", result.Status);
        Assert.Equal("dev_config", result.ConfigSource);
        Assert.Equal(["site", "db"], result.Services.Select(x => x.Name));
        Assert.Equal(3100, result.Services[0].Port);
        Assert.Equal("postgres:17", result.Services[1].Image);
        Assert.All(result.Services, x => Assert.Equal("dev_config", x.Source));
    }

    [Fact]
    public void Saving_wizard_services_preserves_repository_commands_in_preview()
    {
        var detection = Detect(new()
        {
            ["aihub.yaml"] = """
                version: 1
                name: demo
                apps:
                  - name: site
                    stack: node
                    commands: { install: "true", run: "npm run dev" }
                """,
            ["compose.yaml"] = "services:\n  site:\n    build: .\n    command: npm start\n",
        });
        var detected = Assert.Single(detection.Services);
        var saved = DetectionHandler.Validate([new() { Name = detected.Name }], new() { [detected.Name] = detected });
        var yaml = AihubYaml.Write("demo", saved);
        var reloaded = Assert.Single(AihubYaml.Read(yaml)!);
        Assert.Equal("dev_config", reloaded.CommandSources!["run"]);
        Assert.Equal("npm run dev", reloaded.Commands!["run"]);
        var plan = ComposeGenerator.Build([reloaded], 4201);
        Assert.Empty(plan.Problems);
        Assert.Contains("( true ) ", plan.Yaml);
        Assert.Contains("npm run dev", plan.Yaml);
        Assert.DoesNotContain("node --watch", plan.Yaml);
        Assert.DoesNotContain("npm start", plan.Yaml);
    }

    [Fact]
    public void Compose_fills_a_missing_yaml_run_command()
    {
        var result = Detect(new()
        {
            ["aihub.yaml"] = "apps:\n  - { name: site, path: '.', stack: node, commands: { install: 'true' } }",
            ["compose.yaml"] = "services:\n  site:\n    build: .\n    command: npm run custom\n",
        });
        var service = Assert.Single(result.Services);
        Assert.Equal("npm run custom", service.Commands!["run"]);
        Assert.Equal("compose", service.CommandSources!["run"]);
        Assert.Equal("dev_config", service.CommandSources!["install"]);
    }

    [Fact]
    public void Compose_wins_over_detectors()
    {
        var result = Detect(new()
        {
            ["docker-compose.yml"] = "services:\n  api:\n    build: ./server\n    command: go run ./cmd/api\n    ports: ['8081:8080']\n  db:\n    image: postgres:15\n  cache:\n    image: redis:7-alpine\n",
            ["server/go.mod"] = "module x\ngo 1.22\n",
            ["server/main.go"] = "package main",
            ["angular.json"] = "{}",
        });
        Assert.Equal("compose", result.ConfigSource);
        Assert.Equal(["api", "db", "cache"], result.Services.Select(x => x.Name));
        var api = result.Services[0];
        Assert.Equal(("go", "server", 8080), (api.StackId, api.Path, api.Port));
        Assert.Equal("compose", api.CommandSources!["run"]);
        Assert.Contains("go run ./cmd/api", ComposeGenerator.Build([api], 4201).Yaml);
        Assert.Equal("postgres:15", result.Services[1].Image);
        Assert.DoesNotContain(result.Services, x => x.StackId == "angular");
    }

    [Fact]
    public void Ambiguous_projects_ask_questions()
    {
        var result = Detect(new()
        {
            ["svc/Cargo.toml"] = "[package]\nname=\"tool\"\n[dependencies]\nclap=\"4\"\n", ["svc/src/main.rs"] = "fn main() {}",
            ["web/package.json"] = """{"devDependencies":{"vite":"6"}}""",
        });
        Assert.Equal("needs_input", result.Status);
        Assert.Equal(2, result.Questions.Count);
        Assert.All(result.Services, x => Assert.True(x.NeedsInput));
        Assert.Contains(result.Questions, x => x.Service == "web" && x.Options.Contains("react"));
    }

    [Fact]
    public void Rust_and_Go_library_manifests_are_not_runnable_candidates()
    {
        var result = Detect(new()
        {
            ["lib/Cargo.toml"] = "[package]\nname=\"lib\"\n[dependencies]\naxum=\"0.8\"",
            ["lib/src/lib.rs"] = "",
            ["macros/Cargo.toml"] = "[package]\nname=\"macros\"\n[lib]\nproc-macro=true",
            ["macros/src/lib.rs"] = "",
            ["go/go.mod"] = "module example.com/library",
            ["go/main.go"] = "package library",
            ["cmd/Cargo.toml"] = "[package]\nname=\"cmd\"\n[[bin]]\nname=\"cmd\"\npath=\"start.rs\"",
            ["cmd/start.rs"] = "fn main() {}",
        });
        Assert.Equal("cmd", Assert.Single(result.Services).Path);
    }

    [Fact]
    public void Php_with_composer_and_a_public_docroot_is_detected()
    {
        var result = Detect(new()
        {
            ["site/composer.json"] = "{\"require\":{\"php\":\"^8.2\",\"slim/slim\":\"^4\"}}",
            ["site/public/index.php"] = "<?php",
            ["site/src/App.php"] = "<?php",
        });
        var app = Assert.Single(result.Services, x => x.Kind == "app");
        Assert.Equal(("php", "backend", "site", 8000), (app.StackId, app.Role, app.Path, app.Port));
        Assert.Equal("8.2", app.Runtime!["php"]);
        Assert.False(app.NeedsInput);
        Assert.Equal("done", result.Status);
    }

    [Fact]
    public void Php_libraries_and_laravel_are_not_reported_as_generic_php()
    {
        var library = Detect(new() { ["composer.json"] = "{\"type\":\"library\",\"require\":{\"php\":\">=8\"}}", ["src/Thing.php"] = "<?php" });
        Assert.Empty(library.Services);
        var laravel = Detect(new() { ["composer.json"] = "{\"require\":{\"laravel/framework\":\"^12\"}}", ["artisan"] = "", ["public/index.php"] = "<?php" });
        Assert.Equal("laravel", Assert.Single(laravel.Services).StackId);
    }

    [Fact]
    public void Plain_php_with_an_index_file_is_detected_once()
    {
        var result = Detect(new() { ["index.php"] = "<?php", ["lib/db.php"] = "<?php", ["admin/index.php"] = "<?php" });
        Assert.Equal(["admin", "api"], result.Services.Where(x => x.Kind == "app").Select(x => x.Name).Order());
        var withComposer = Detect(new() { ["composer.json"] = "{\"require\":{\"php\":\"^8\"}}", ["public/index.php"] = "<?php" });
        var app = Assert.Single(withComposer.Services);
        Assert.Equal(".", app.Path);
    }

    [Fact]
    public void Compose_php_fpm_and_unknown_services_do_not_trigger_questions()
    {
        var result = Detect(new()
        {
            ["docker-compose.yml"] = """
                services:
                  php:
                    build:
                      context: ./docker/php
                      dockerfile: Dockerfile
                    volumes: ['./src:/var/www/html', './php.ini:/usr/local/etc/php/php.ini']
                    ports: ['9000:9000']
                  web-terminal:
                    build: ./docker/terminal
                  nginx:
                    image: nginx:1.27
                    ports: ['8080:80']
                  db:
                    image: mysql:8
                """,
            ["docker/php/Dockerfile"] = "FROM composer:2 AS vendor\nFROM php:8.3-fpm-alpine\nRUN docker-php-ext-install pdo_mysql\nEXPOSE 9000\n",
            ["docker/terminal/Dockerfile"] = "FROM alpine:3.20\nRUN apk add ttyd\nCMD [\"ttyd\", \"sh\"]\n",
        });
        Assert.Equal("done", result.Status);
        Assert.Empty(result.Questions);
        var php = result.Services.Single(x => x.Name == "php");
        Assert.Equal(("php", "docker/php", 8000, false), (php.StackId, php.Path, php.Port, php.NeedsInput));
        var terminal = result.Services.Single(x => x.Name == "web-terminal");
        Assert.Equal(("service", "custom", false), (terminal.Kind, terminal.StackId, terminal.Enabled));
        Assert.Contains(result.Services, x => x.Name == "nginx" && x.Kind == "service");
        Assert.Contains(result.Services, x => x.Name == "db" && x.StackId == "mysql");
    }

    [Fact]
    public void Compose_php_image_uses_the_mounted_folder_as_its_code()
    {
        var result = Detect(new()
        {
            ["compose.yaml"] = "services:\n  app:\n    image: php:8.2-apache\n    volumes:\n      - ./www:/var/www/html\n      - dbdata:/data\n",
            ["www/index.php"] = "<?php",
        });
        var app = Assert.Single(result.Services);
        Assert.Equal(("app", "php", "www", "compose"), (app.Name, app.StackId, app.Path, app.Source));
        Assert.False(app.NeedsInput);
    }

    [Fact]
    public void Compose_service_without_any_clue_asks_with_a_stack_choice()
    {
        var result = Detect(new() { ["docker-compose.yml"] = "services:\n  mystery:\n    build: ./nothing\n" }, "nothing/readme.txt");
        Assert.Equal("needs_input", result.Status);
        var question = Assert.Single(result.Questions);
        Assert.Equal("mystery", question.Service);
        Assert.Contains("php", question.Options);
        Assert.Contains("other", question.Options);
        Assert.True(result.Services.Single().NeedsInput);
    }

    [Theory]
    [InlineData("FROM php:8.2-fpm\nEXPOSE 9000", "php", true)]
    [InlineData("FROM --platform=linux/amd64 node:22-alpine AS build\nFROM nginx:alpine\nEXPOSE 80", "node", false)]
    [InlineData("FROM python:3.12-slim\nEXPOSE 8000", "python", false)]
    [InlineData("FROM golang:1.23 AS b\nFROM scratch", "go", false)]
    [InlineData("FROM ubuntu:24.04\nRUN apt-get update && apt-get install -y php8.3-fpm nginx", "php", true)]
    public void Dockerfile_base_images_tell_the_stack(string dockerfile, string stack, bool fpm)
    {
        var inference = DockerfileReader.Infer(dockerfile);
        Assert.NotNull(inference);
        Assert.Equal((stack, fpm), (inference.StackId, inference.Fpm));
        Assert.Null(DockerfileReader.Infer("FROM alpine:3.20\nRUN apk add ttyd"));
        Assert.Null(DockerfileReader.Infer(null));
    }

    [Fact]
    public void Ai_answers_become_validated_ai_sourced_services()
    {
        var services = AiSetup.Parse("""
            Notes first.
            ```yaml
            version: 1
            apps:
              - { name: "My App!", path: "../escape", role: nonsense, stack_id: php, port: 99999, commands: { run: "php -S 0.0.0.0:8000", bogus: "x", build: "" } }
              - { name: "My App!", path: web, role: frontend, stack_id: vite-react }
            services:
              - { name: cache, kind: redis }
            ```
            Check .env.
            """);
        Assert.NotNull(services);
        Assert.Equal(["my-app", "my-app-2", "cache"], services.Select(x => x.Name));
        var first = services[0];
        Assert.Equal((".", "backend", (int?)null, "ai"), (first.Path, first.Role, first.Port, first.Source));
        Assert.Equal(["run"], first.Commands!.Keys);
        Assert.Equal("ai", first.CommandSources!["run"]);
        Assert.Equal("frontend", services[1].Role);
        Assert.Equal("redis", services[2].StackId);
        Assert.Equal("Notes first.\n\nCheck .env.", AiSetup.Notes("Notes first.\n```yaml\nversion: 1\n```\n\nCheck .env."));
        Assert.Null(AiSetup.Parse("no yaml here"));
        Assert.Null(AiSetup.Parse(null));
        Assert.Null(AiSetup.Parse("```yaml\nversion: 1\n```"));
    }

    [Fact]
    public void Php_preview_profile_serves_the_docroot_with_the_builtin_server()
    {
        var profile = StackProfiles.For("php", null);
        Assert.NotNull(profile);
        Assert.Contains("php -S 0.0.0.0:{port}", profile.Dev, StringComparison.Ordinal);
        Assert.Contains("composer install", profile.Install, StringComparison.Ordinal);
    }

    [Fact]
    public void Empty_or_unknown_repo_needs_input()
    {
        var result = Detect(new() { ["README.md"] = "hi" });
        Assert.Equal("needs_input", result.Status);
        Assert.Empty(result.Services);
        Assert.Single(result.Questions);
    }

    [Fact]
    public void Ignores_vendored_and_build_folders_and_virtual_workspaces()
    {
        var result = Detect(new()
        {
            ["node_modules/x/package.json"] = """{"dependencies":{"express":"4"}}""",
            ["Cargo.toml"] = "[workspace]\nmembers=[\"crates/a\"]\n",
            ["crates/a/Cargo.toml"] = "[package]\nname=\"a\"\n[dependencies]\naxum=\"0.8\"\n", ["crates/a/src/main.rs"] = "fn main() {}",
        });
        Assert.Equal("a", Assert.Single(result.Services).Name);
    }

    [Fact]
    public void Yaml_round_trips_and_follows_the_schema_shape()
    {
        var result = Detect(new()
        {
            ["frontend/angular.json"] = "{}",
            ["backend/Cargo.toml"] = "[package]\nname=\"a\"\n[dependencies]\naxum=\"0.8\"\n", ["backend/src/main.rs"] = "fn main() {}",
            ["backend/.env"] = "DATABASE_URL=postgres://u:p@h/db\nDB_CONNECTION=sqlsrv\n",
        });
        var yaml = AihubYaml.Write("My Project", result.Services);
        Assert.Contains("name: my-project", yaml, StringComparison.Ordinal);
        Assert.Contains("stack: other", yaml, StringComparison.Ordinal);
        Assert.Contains("stack_id: angular", yaml, StringComparison.Ordinal);
        Assert.Contains("kind: custom", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("p@h", yaml, StringComparison.Ordinal);

        var back = AihubYaml.Read(yaml)!;
        Assert.Equal(result.Services.Select(x => (x.Name, x.Kind, x.StackId, x.Port)), back.Select(x => (x.Name, x.Kind, x.StackId, x.Port)));
    }

    [Fact]
    public void Plans_only_files_that_exist_and_caps_the_list()
    {
        var files = Enumerable.Range(0, 200).ToDictionary(i => $"d{i}/package.json", _ => "{}");
        var tree = new RepoSnapshot(files.Keys.Select(x => (x, false)));
        var plan = DetectionEngine.PlanReads(tree);
        Assert.Equal(DetectionEngine.MaxFilesToRead, plan.Count);
        Assert.All(plan, x => Assert.True(tree.FileExists(x)));
    }
}
