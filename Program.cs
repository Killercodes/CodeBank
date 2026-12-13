using CodeBank;
using Microsoft.Extensions.Logging;


var builder = WebApplication.CreateBuilder(args);

var hostname = builder.Configuration.GetValue<string?>("CodeBank:Host") ?? "localhost";
var port = builder.Configuration.GetValue<int?>("CodeBank:Port") ?? 5555;
var logsPath = builder.Configuration["CodeBank:LogsPath"] ?? Path.Combine(AppContext.BaseDirectory, "logs");

builder.WebHost.UseUrls($"http://{hostname}:{port}");

builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddProvider(new FileLoggerProvider(logsPath, LogLevel.Information));

builder.Services.AddSingleton<GitRepositoryService>();

var app = builder.Build();
var startupLogger = app.Logger;

startupLogger.LogInformation("Step 1 (Startup): Application built.");
startupLogger.LogInformation("Step 2 (Startup): Binding HTTP server to http://{hostname}:{Port}.", hostname,port);
startupLogger.LogInformation("Step 3 (Startup): Writing text logs to '{LogsPath}'.", Path.GetFullPath(logsPath));

app.UseDefaultFiles();
app.UseStaticFiles();
startupLogger.LogInformation("Step 4 (Startup): Configured default and static file middleware.");

app.Map("/{owner}/{repoGit:regex(^.+\\.git$)}/{**rest}", async (
    string owner,
    string repoGit,
    string? rest,
    HttpContext ctx,
    GitRepositoryService git,
    CancellationToken ct) =>
{
    await git.HandleHttpBackendAsync(ctx, ct);
});

var api = app.MapGroup("/api");

api.MapGet("/repos", async (string? q,string? sort,HttpContext ctx,GitRepositoryService git,ILogger<Program> logger,CancellationToken ct) =>
{
    logger.LogInformation("API Step 1 (GET /api/repos): Request received q='{Query}', sort='{Sort}'.", q ?? "", sort ?? "updated");
    var repos = await git.ListRepositoriesAsync(q, sort ?? "updated", ct);
    var baseUrl = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
    var enriched = repos.Select(r => new
    {
        r.Owner,
        r.Name,
        r.FullName,
        r.Description,
        r.DefaultBranch,
        r.SizeBytes,
        r.LastUpdatedUtc,
        r.CreatedOn,
        r.LocalClonePath,
        r.RelativePath,
        HttpCloneUrl = $"{baseUrl}/{r.Owner}/{r.Name}.git"
    }).ToList();

    logger.LogInformation("API Step 2 (GET /api/repos): Returning {Count} repositories.", enriched.Count);
    return Results.Ok(enriched);
});

api.MapPost("/repos", async (CreateRepoRequest req,GitRepositoryService git,ILogger<Program> logger,CancellationToken ct) =>
{
    logger.LogInformation("API Step 1 (POST /api/repos): Request received for owner='{Owner}', name='{Name}', branch='{Branch}'.",
        req.Owner, req.Name, req.DefaultBranch ?? "main");
    try
    {
        var created = await git.CreateRepositoryAsync(req.Owner,req.Name,req.Description,
            string.IsNullOrWhiteSpace(req.DefaultBranch) ? "main" : req.DefaultBranch,
            ct);
        logger.LogInformation("API Step 2 (POST /api/repos): Created repository '{FullName}'.", created.FullName);
        return Results.Created($"/api/repos/{created.Owner}/{created.Name}", created);
    }
    catch (ArgumentException ex)
    {
        logger.LogWarning("API Step 2 (POST /api/repos): Bad request - {Message}", ex.Message);
        return Results.BadRequest(new { error = ex.Message });
    }
    catch (InvalidOperationException ex)
    {
        logger.LogWarning("API Step 2 (POST /api/repos): Conflict - {Message}", ex.Message);
        return Results.Conflict(new { error = ex.Message });
    }
});

api.MapPost("/merge", async (CreateRepoRequest req,HttpContext ctx,GitRepositoryService git,ILogger<Program> logger) =>
{
    logger.LogInformation("API Step 1 (POST /api/merge/{Owner}/{Name}): Request received.", req.Owner,req.Name);

    try
    {
        var deleted = await git.MergeBranchIntoMasterAsync( req.Owner,req.Name,req.DefaultBranch);
        logger.LogInformation("API Step 3 (POST /api/repos/merge/{Owner}/{Name}): Deleted={Deleted}.", req.Owner, req.Name, deleted);
        return Results.Ok(deleted);
    }
    catch (ArgumentException ex)
    {
        logger.LogWarning("API Step 3 (DELETE /api/repos/{Owner}/{Name}): Bad request - {Message}", req.Owner, req.Name, ex.Message);
        return Results.BadRequest(new { error = ex.Message });
    }
});


api.MapDelete("/repos/{owner}/{name}", async (
    string owner,
    string name,
    HttpContext ctx,
    GitRepositoryService git,
    ILogger<Program> logger) =>
{
    logger.LogInformation("API Step 1 (DELETE /api/repos/{Owner}/{Name}): Request received.", owner, name);
    var isGod = string.Equals(ctx.Request.Query["god"], "true", StringComparison.OrdinalIgnoreCase);
    if (!isGod)
    {
        logger.LogWarning("API Step 2 (DELETE /api/repos/{Owner}/{Name}): Rejected because ?god=true was not provided.", owner, name);
        return Results.Forbid();
    }

    try
    {
        var deleted = await git.DeleteRepositoryAsync(owner, name);
        logger.LogInformation("API Step 3 (DELETE /api/repos/{Owner}/{Name}): Deleted={Deleted}.", owner, name, deleted);
        return deleted ? Results.NoContent() : Results.NotFound();
    }
    catch (ArgumentException ex)
    {
        logger.LogWarning("API Step 3 (DELETE /api/repos/{Owner}/{Name}): Bad request - {Message}", owner, name, ex.Message);
        return Results.BadRequest(new { error = ex.Message });
    }
});

api.MapGet("/repos/{owner}/{name}/branches", async (
    string owner,
    string name,
    GitRepositoryService git,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    logger.LogInformation("API Step 1 (GET branches): Request for '{Owner}/{Name}'.", owner, name);
    var branches = await git.GetBranchesAsync(owner, name, ct);
    logger.LogInformation("API Step 2 (GET branches): Returned {Count} branches for '{Owner}/{Name}'.", branches.Count, owner, name);
    return Results.Ok(branches);
});

api.MapGet("/repos/{owner}/{name}/commits", async (
    string owner,
    string name,
    GitRepositoryService git,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    logger.LogInformation("API Step 1 (GET branches): Request for '{Owner}/{Name}'.", owner, name);
    var branches = await git.GetLogsAsync(owner, name, ct);
    logger.LogInformation("API Step 2 (GET branches): Returned {Count} branches for '{Owner}/{Name}'.", branches.Count, owner, name);
    return Results.Ok(branches);
});

api.MapGet("/repos/{owner}/{name}/tree", async (
    string owner,
    string name,
    string? @ref,
    string? path,
    GitRepositoryService git,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    logger.LogInformation("API Step 1 (GET tree): Request for '{Owner}/{Name}', ref='{Ref}', path='{Path}'.", owner, name, @ref ?? "", path ?? "");
    var entries = await git.GetTreeAsync(owner, name, @ref, path, ct);
    logger.LogInformation("API Step 2 (GET tree): Returned {Count} entries for '{Owner}/{Name}'.", entries.Count, owner, name);
    return Results.Ok(entries);
});

api.MapGet("/repos/{owner}/{name}/blob", async (
    string owner,
    string name,
    string path,
    string? @ref,
    GitRepositoryService git,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    logger.LogInformation("API Step 1 (GET blob): Request for '{Owner}/{Name}', path='{Path}', ref='{Ref}'.", owner, name, path, @ref ?? "");
    var file = await git.GetFileAsync(owner, name, path, @ref, ct);
    if (file is null)
    {
        logger.LogWarning("API Step 2 (GET blob): File '{Path}' not found in '{Owner}/{Name}'.", path, owner, name);
        return Results.NotFound();
    }

    logger.LogInformation("API Step 2 (GET blob): Returned file '{Path}' from '{Owner}/{Name}'.", path, owner, name);
    return Results.Ok(file);
});

startupLogger.LogInformation("Step 5 (Startup): Running Kestrel host.");
app.Run();

record CreateRepoRequest(string Owner, string Name, string? Description, string? DefaultBranch);
