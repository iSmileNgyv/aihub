FROM mcr.microsoft.com/dotnet/sdk:10.0 AS dependencies
COPY . /src/
WORKDIR /src/frontend
RUN set -- $(grep -l 'Microsoft.NET.Sdk.Web' ./*.csproj); test "$#" -eq 1 && dotnet restore "$1" 
FROM dependencies AS build
RUN set -- $(grep -l 'Microsoft.NET.Sdk.Web' ./*.csproj); test "$#" -eq 1 && dotnet publish "$1" -c Release --no-restore -o /out && config=$(find /out -maxdepth 1 -name '*.runtimeconfig.json' | head -n 1) && test -n "$config" && basename "$config" .runtimeconfig.json > /out/.aihub-entry
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out/ ./
USER 1654:1654
ENTRYPOINT ["sh", "-c", "exec dotnet \"$(cat .aihub-entry).dll\""]
