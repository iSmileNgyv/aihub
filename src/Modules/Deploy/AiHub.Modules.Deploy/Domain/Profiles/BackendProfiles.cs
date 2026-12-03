using AiHub.Modules.Projects.Contracts;

namespace AiHub.Modules.Deploy.Domain;

internal sealed class RustProfile : ProductionProfile
{
    public override AppPlan Plan(DeployApp app, YamlApp? yaml, bool test) =>
        Recipe(app, yaml, Port(app, yaml, 8080), $"rust:{Version(app, "rust", "1")}-bookworm", "cargo fetch",
            """cargo build --release --target-dir /target && set -- $(find /target/release -maxdepth 1 -type f -executable); test "$#" -eq 1 && cp "$1" /app-binary""",
            """
            FROM debian:bookworm-slim
            RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates libssl3 && rm -rf /var/lib/apt/lists/*
            COPY --from=build /app-binary /app
            USER 65532
            ENTRYPOINT ["/app"]
            """,
            [new("missing_cargo_manifest", "test -f Cargo.toml", "Add Cargo.toml with a runnable binary target."),
             new("missing_rust_entry", "test -f src/main.rs || test -d src/bin || grep -Fq '[[bin]]' Cargo.toml", "Declare one runnable Cargo binary.")], test);
}

internal sealed class GoProfile : ProductionProfile
{
    public override AppPlan Plan(DeployApp app, YamlApp? yaml, bool test) =>
        Recipe(app, yaml, Port(app, yaml, 8080), $"golang:{Version(app, "go", "1.25")}-alpine", "go mod download",
            "CGO_ENABLED=0 go build -trimpath -o /app-binary .",
            """
            FROM scratch
            COPY --from=build /etc/ssl/certs/ca-certificates.crt /etc/ssl/certs/
            COPY --from=build /app-binary /app
            USER 65532:65532
            ENTRYPOINT ["/app"]
            """,
            [new("missing_go_module", "test -f go.mod", "Add go.mod in the app directory."),
             new("missing_go_entry", """grep -Eq '^package[[:space:]]+main([[:space:]]|$)' ./*.go""", "Add a runnable main package in the app directory.")], test);
}

internal sealed class SpringProfile : ProductionProfile
{
    public override AppPlan Plan(DeployApp app, YamlApp? yaml, bool test)
    {
        var java = Version(app, "java", "21");
        return Recipe(app, yaml, Port(app, yaml, 8080), $"eclipse-temurin:{java}-jdk-jammy",
            "apt-get update && apt-get install -y --no-install-recommends maven unzip curl && rm -rf /var/lib/apt/lists/*",
            """if [ -f build.gradle ] || [ -f build.gradle.kts ]; then if [ -f gradlew ]; then gradle='sh ./gradlew'; else curl -fsSL https://services.gradle.org/distributions/gradle-8.14.3-bin.zip -o /tmp/gradle.zip && unzip -q /tmp/gradle.zip -d /opt; gradle=/opt/gradle-8.14.3/bin/gradle; fi; $gradle --no-daemon bootJar || exit; set -- build/libs/*.jar; else if [ -f mvnw ]; then mvn='sh ./mvnw'; else mvn=mvn; fi; $mvn -B -DskipTests package spring-boot:repackage || exit; set -- target/*.jar; fi; for jar in "$@"; do if jar tf "$jar" | grep -q '^BOOT-INF/'; then cp "$jar" /app.jar && exit 0; fi; done; echo 'No executable Spring Boot jar was produced' >&2; exit 1""",
            $"""
            FROM eclipse-temurin:{java}-jre-alpine
            COPY --from=build /app.jar /app.jar
            USER 65532
            ENTRYPOINT ["java", "-XX:MaxRAMPercentage=65", "-Xmx384m", "-jar", "/app.jar"]
            """,
            [new("missing_boot_jar", """if [ -f build.gradle ] || [ -f build.gradle.kts ]; then grep -Eq 'org\.springframework\.boot|bootJar' build.gradle*; else grep -Fq spring-boot-maven-plugin pom.xml; fi""",
                "Enable Gradle bootJar or the Spring Boot Maven repackage plugin in the app build.")], test);
    }
}

internal sealed class DotnetProfile : ProductionProfile
{
    private const string Project = """set -- $(grep -l 'Microsoft.NET.Sdk.Web' ./*.csproj); test "$#" -eq 1""";

    public override AppPlan Plan(DeployApp app, YamlApp? yaml, bool test)
    {
        var version = Version(app, "dotnet", "10.0");
        version = string.Join('.', version.Split('.').Take(2));
        return Recipe(app, yaml, Port(app, yaml, 8080), $"mcr.microsoft.com/dotnet/sdk:{version}",
            Project + """ && dotnet restore "$1" """,
            Project + """ && dotnet publish "$1" -c Release --no-restore -o /out && config=$(find /out -maxdepth 1 -name '*.runtimeconfig.json' | head -n 1) && test -n "$config" && basename "$config" .runtimeconfig.json > /out/.aihub-entry""",
            $"""
            FROM mcr.microsoft.com/dotnet/aspnet:{version}
            WORKDIR /app
            COPY --from=build /out/ ./
            USER 1654:1654
            ENTRYPOINT ["sh", "-c", "exec dotnet \"$(cat .aihub-entry).dll\""]
            """,
            [new("missing_web_csproj", Project, "Put exactly one ASP.NET Core web project in the app directory.")], test);
    }
}

internal sealed class LaravelProfile : ProductionProfile
{
    public override AppPlan Plan(DeployApp app, YamlApp? yaml, bool test)
    {
        var php = Version(app, "php", "8.4");
        var image = $"dunglas/frankenphp:1-php{php}-bookworm";
        var port = Port(app, yaml, 8000);
        return Recipe(app, yaml, port, image,
            test && Command(yaml, "test") is not null ? "composer install --no-interaction --prefer-dist" : ":",
            """
            mkdir /out && cp -a . /out/ && cd /out && composer install --no-dev --no-interaction --prefer-dist --optimize-autoloader
            """,
            $"""
            FROM runtime-base AS runtime
            WORKDIR /app
            COPY --from=build /out/ ./
            ENV APP_ENV=production APP_DEBUG=false
            ENTRYPOINT ["sh", "-c", "php artisan config:cache && exec frankenphp php-server --root public --listen :{port}"]
            """,
            [new("missing_laravel_entry", "test -f composer.json && test -f artisan && test -f public/index.php",
                "Add composer.json, artisan and public/index.php to the Laravel app.")], test,
            setup: "install-php-extensions pdo_mysql pdo_pgsql intl zip mbstring @composer");
    }
}

internal sealed class PythonProfile : ProductionProfile
{
    private const string Manifest = "test -f requirements.txt || test -f pyproject.toml || test -f setup.py || test -f Pipfile";
    private const string Entry = "test -f main.py || test -f app.py || find . -mindepth 2 -maxdepth 3 \\( -name asgi.py -o -name wsgi.py \\) | grep -q .";

    public override AppPlan Plan(DeployApp app, YamlApp? yaml, bool test)
    {
        var image = $"python:{Version(app, "python", "3.13")}-slim-bookworm";
        return Recipe(app, yaml, Port(app, yaml, 8000), image,
            """python -m venv /venv && if [ -f requirements.txt ]; then /venv/bin/pip install -r requirements.txt; elif [ -f Pipfile ]; then pip install pipenv && (export PIPENV_ACTIVE=1 VIRTUAL_ENV=/venv PATH="/venv/bin:$PATH"; if [ -f Pipfile.lock ]; then pipenv sync; else pipenv install; fi); else /venv/bin/pip install .; fi && /venv/bin/pip install 'uvicorn<1' 'gunicorn<24' """,
            """
            mkdir /out && cp -a . /out/ && if file=$(find . -mindepth 2 -maxdepth 3 -name wsgi.py | head -n 1) && [ -n "$file" ]; then server=gunicorn; object=application; elif file=$(find . -mindepth 2 -maxdepth 3 -name asgi.py | head -n 1) && [ -n "$file" ]; then server=uvicorn; object=application; else if [ -f main.py ]; then file=./main.py; else file=./app.py; fi; if grep -q Flask "$file"; then server=gunicorn; else server=uvicorn; fi; object=app; fi; module=${file#./}; module=${module%.py}; module=$(printf '%s' "$module" | tr / .); if [ "$server" = gunicorn ]; then args='--bind 0.0.0.0:$PORT'; else args='--host 0.0.0.0 --port $PORT'; fi; printf 'exec /venv/bin/%s %s %s:%s\n' "$server" "$args" "$module" "$object" > /out/.aihub-start
            """,
            $"""
            FROM {image}
            WORKDIR /app
            COPY --from=build /venv/ /venv/
            COPY --from=build /out/ ./
            USER 65532
            ENTRYPOINT ["sh", ".aihub-start"]
            """,
            [new("missing_python_manifest", Manifest, "Add a supported Python dependency manifest."),
             new("missing_python_entry", Entry, "Add app.py, main.py, or a Django WSGI/ASGI module.")], test);
    }
}
