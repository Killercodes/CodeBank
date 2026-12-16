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
        var deleted = await git.MergeBranchIntoMasterAsync( req.Owner,req.Name,req.DefaultBranch ?? string.Empty);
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
        return Results.Json(new { error = "God mode (?god=true) is required." }, statusCode: StatusCodes.Status403Forbidden);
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

api.MapPatch("/repos/{owner}/{name}", async (
    string owner,
    string name,
    UpdateRepositoryRequest req,
    HttpContext ctx,
    GitRepositoryService git,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    logger.LogInformation("API Step 1 (PATCH repo): Request for '{Owner}/{Name}'.", owner, name);
    var isGod = string.Equals(ctx.Request.Query["god"], "true", StringComparison.OrdinalIgnoreCase);
    if (!isGod)
    {
        logger.LogWarning("API Step 2 (PATCH repo): Rejected because ?god=true was not provided.");
        return Results.Json(new { error = "God mode (?god=true) is required." }, statusCode: StatusCodes.Status403Forbidden);
    }

    try
    {
        var summary = await git.UpdateRepositoryDescriptionAsync(owner, name, req.Description, ct);
        logger.LogInformation("API Step 2 (PATCH repo): Updated '{FullName}'.", summary.FullName);
        return Results.Ok(summary);
    }
    catch (DirectoryNotFoundException ex)
    {
        logger.LogWarning("API Step 2 (PATCH repo): Repository not found - {Message}", ex.Message);
        return Results.NotFound(new { error = ex.Message });
    }
    catch (ArgumentException ex)
    {
        logger.LogWarning("API Step 2 (PATCH repo): Bad request - {Message}", ex.Message);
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
    logger.LogInformation("API Step 1 (GET commits): Request for '{Owner}/{Name}'.", owner, name);
    var branches = await git.GetLogsAsync(owner, name, ct);
    logger.LogInformation("API Step 2 (GET commits): Returned {Count} commits for '{Owner}/{Name}'.", branches.Count, owner, name);
    return Results.Ok(branches);
});

api.MapGet("/repos/{owner}/{name}/commits/{commitId}", async (
    string owner,
    string name,
    string commitId,
    GitRepositoryService git,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    logger.LogInformation("API Step 1 (GET commit): Request for '{Owner}/{Name}', commit='{CommitId}'.", owner, name, commitId);
    try
    {
        var detail = await git.GetCommitDetailAsync(owner, name, commitId, ct);
        if (detail is null)
        {
            logger.LogWarning("API Step 2 (GET commit): Commit '{CommitId}' not found in '{Owner}/{Name}'.", commitId, owner, name);
            return Results.NotFound(new { error = "Commit not found." });
        }

        logger.LogInformation("API Step 2 (GET commit): Returned commit '{CommitId}' for '{Owner}/{Name}'.", commitId, owner, name);
        return Results.Ok(detail);
    }
    catch (DirectoryNotFoundException ex)
    {
        logger.LogWarning("API Step 2 (GET commit): Repository not found - {Message}", ex.Message);
        return Results.NotFound(new { error = ex.Message });
    }
    catch (ArgumentException ex)
    {
        logger.LogWarning("API Step 2 (GET commit): Bad request - {Message}", ex.Message);
        return Results.BadRequest(new { error = ex.Message });
    }
});

api.MapGet("/repos/{owner}/{name}/file-history", async (
    string owner,
    string name,
    string? path,
    GitRepositoryService git,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    logger.LogInformation("API Step 1 (GET file-history): Request for '{Owner}/{Name}', path='{Path}'.", owner, name, path ?? "");
    try
    {
        var history = await git.GetFileHistoryAsync(owner, name, path ?? string.Empty, ct);
        logger.LogInformation("API Step 2 (GET file-history): Returned {Count} entries for '{Owner}/{Name}'.", history.Count, owner, name);
        return Results.Ok(history);
    }
    catch (DirectoryNotFoundException ex)
    {
        logger.LogWarning("API Step 2 (GET file-history): Repository not found - {Message}", ex.Message);
        return Results.NotFound(new { error = ex.Message });
    }
    catch (ArgumentException ex)
    {
        logger.LogWarning("API Step 2 (GET file-history): Bad request - {Message}", ex.Message);
        return Results.BadRequest(new { error = ex.Message });
    }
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

api.MapGet("/repos/{owner}/{name}/issues", async (
    string owner,
    string name,
    string? state,
    GitRepositoryService git,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    logger.LogInformation("API Step 1 (GET issues): Request for '{Owner}/{Name}' with state='{State}'.", owner, name, state ?? "all");
    try
    {
        var issues = await git.GetIssuesAsync(owner, name, state, ct);
        logger.LogInformation("API Step 2 (GET issues): Returning {Count} issues for '{Owner}/{Name}'.", issues.Count, owner, name);
        return Results.Ok(issues);
    }
    catch (DirectoryNotFoundException ex)
    {
        logger.LogWarning("API Step 2 (GET issues): Repository not found - {Message}", ex.Message);
        return Results.NotFound(new { error = ex.Message });
    }
    catch (ArgumentException ex)
    {
        logger.LogWarning("API Step 2 (GET issues): Bad request - {Message}", ex.Message);
        return Results.BadRequest(new { error = ex.Message });
    }
});

api.MapPost("/repos/{owner}/{name}/issues", async (
    string owner,
    string name,
    CreateIssueRequest req,
    GitRepositoryService git,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    logger.LogInformation("API Step 1 (POST issues): Creating issue for '{Owner}/{Name}'.", owner, name);
    try
    {
        var issue = await git.CreateIssueAsync(owner, name, req.Title, req.Body, req.Author, ct);
        logger.LogInformation("API Step 2 (POST issues): Created issue #{IssueId} for '{Owner}/{Name}'.", issue.Id, owner, name);
        return Results.Created($"/api/repos/{owner}/{name}/issues/{issue.Id}", issue);
    }
    catch (DirectoryNotFoundException ex)
    {
        logger.LogWarning("API Step 2 (POST issues): Repository not found - {Message}", ex.Message);
        return Results.NotFound(new { error = ex.Message });
    }
    catch (ArgumentException ex)
    {
        logger.LogWarning("API Step 2 (POST issues): Bad request - {Message}", ex.Message);
        return Results.BadRequest(new { error = ex.Message });
    }
});

api.MapPatch("/repos/{owner}/{name}/issues/{id:int}", async (
    string owner,
    string name,
    int id,
    UpdateIssueRequest req,
    GitRepositoryService git,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    logger.LogInformation("API Step 1 (PATCH issues): Updating issue #{IssueId} for '{Owner}/{Name}'.", id, owner, name);
    try
    {
        var issue = await git.UpdateIssueAsync(owner, name, id, req.Title, req.Body, req.State, ct);
        logger.LogInformation("API Step 2 (PATCH issues): Updated issue #{IssueId} for '{Owner}/{Name}'.", id, owner, name);
        return Results.Ok(issue);
    }
    catch (DirectoryNotFoundException ex)
    {
        logger.LogWarning("API Step 2 (PATCH issues): Repository not found - {Message}", ex.Message);
        return Results.NotFound(new { error = ex.Message });
    }
    catch (KeyNotFoundException ex)
    {
        logger.LogWarning("API Step 2 (PATCH issues): Issue not found - {Message}", ex.Message);
        return Results.NotFound(new { error = ex.Message });
    }
    catch (ArgumentException ex)
    {
        logger.LogWarning("API Step 2 (PATCH issues): Bad request - {Message}", ex.Message);
        return Results.BadRequest(new { error = ex.Message });
    }
});

api.MapGet("/repos/{owner}/{name}/issues/{id:int}/comments", async (
    string owner,
    string name,
    int id,
    GitRepositoryService git,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    logger.LogInformation("API Step 1 (GET issue comments): Request for issue #{IssueId} in '{Owner}/{Name}'.", id, owner, name);
    try
    {
        var comments = await git.GetIssueCommentsAsync(owner, name, id, ct);
        logger.LogInformation("API Step 2 (GET issue comments): Returning {Count} comments for issue #{IssueId}.", comments.Count, id);
        return Results.Ok(comments);
    }
    catch (DirectoryNotFoundException ex)
    {
        logger.LogWarning("API Step 2 (GET issue comments): Repository not found - {Message}", ex.Message);
        return Results.NotFound(new { error = ex.Message });
    }
    catch (KeyNotFoundException ex)
    {
        logger.LogWarning("API Step 2 (GET issue comments): Issue not found - {Message}", ex.Message);
        return Results.NotFound(new { error = ex.Message });
    }
});

api.MapPost("/repos/{owner}/{name}/issues/{id:int}/comments", async (
    string owner,
    string name,
    int id,
    CreateIssueCommentRequest req,
    GitRepositoryService git,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    logger.LogInformation("API Step 1 (POST issue comments): Adding comment to issue #{IssueId} in '{Owner}/{Name}'.", id, owner, name);
    try
    {
        var comment = await git.AddIssueCommentAsync(owner, name, id, req.Body, req.Author, ct);
        logger.LogInformation("API Step 2 (POST issue comments): Added comment #{CommentId} to issue #{IssueId}.", comment.Id, id);
        return Results.Created($"/api/repos/{owner}/{name}/issues/{id}/comments/{comment.Id}", comment);
    }
    catch (DirectoryNotFoundException ex)
    {
        logger.LogWarning("API Step 2 (POST issue comments): Repository not found - {Message}", ex.Message);
        return Results.NotFound(new { error = ex.Message });
    }
    catch (KeyNotFoundException ex)
    {
        logger.LogWarning("API Step 2 (POST issue comments): Issue not found - {Message}", ex.Message);
        return Results.NotFound(new { error = ex.Message });
    }
    catch (ArgumentException ex)
    {
        logger.LogWarning("API Step 2 (POST issue comments): Bad request - {Message}", ex.Message);
        return Results.BadRequest(new { error = ex.Message });
    }
});

startupLogger.LogInformation("Step 5 (Startup): Running Kestrel host.");
app.Run();

record CreateRepoRequest(string Owner, string Name, string? Description, string? DefaultBranch);

record UpdateRepositoryRequest(string? Description);
record CreateIssueRequest(string? Title, string? Body, string? Author);
record UpdateIssueRequest(string? Title, string? Body, string? State);
record CreateIssueCommentRequest(string? Body, string? Author);
