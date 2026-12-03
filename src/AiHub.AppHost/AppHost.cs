var builder = DistributedApplication.CreateBuilder(args);

const string RolesKey = "AiHub__Roles";

// Must match ConnectionNames.Database in AiHub.BuildingBlocks (the AppHost does not reference it).
const string DatabaseName = "aihub";

// One Postgres server; the database name doubles as the connection string name the host reads.
var postgres = builder.AddPostgres("postgres").WithDataVolume();
var database = postgres.AddDatabase(DatabaseName);

// Same codebase, two roles.
builder.AddProject<Projects.AiHub_Host>("aihub-api")
    .WithReference(database)
    .WaitFor(database)
    .WithEnvironment(RolesKey, "Api")
    .WithEnvironment("Database__MigrateOnStartup", "true")
    .WithExternalHttpEndpoints();

builder.AddProject<Projects.AiHub_Host>("aihub-worker")
    .WithReference(database)
    .WaitFor(database)
    .WithEnvironment(RolesKey, "Worker");

await builder.Build().RunAsync();
