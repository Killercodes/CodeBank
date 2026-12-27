using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace CodeBank;


public sealed record CommitDto(
    string CommitId,
    DateTimeOffset Date,
    string Message,
    string Stats,
    int FilesChanged,
    int Insertions,
    int Deletions);

public sealed record FileHistoryEntryDto(
    string CommitId,
    DateTimeOffset Date,
    string Subject,
    string Patch);

public sealed record CommitDetailDto(
    string CommitId,
    string Output);
public record RepoSummary(
    string Owner,
    string Name,
    string FullName,
    string Description,
    string DefaultBranch,
    long SizeBytes,
    DateTime LastUpdatedUtc,
    DateTime CreatedOn,
    string RelativePath,
    string LocalClonePath);

public record TreeEntry(
    string Mode,
    string Type,
    string Hash,
    string Name,
    string Path);

public record FileContentResult(
    string Path,
    string Reference,
    bool IsBinary,
    string Content);

public sealed class IssueCommentRecord
{
    public int Id { get; set; }
    public string Author { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class IssueRecord
{
    public int Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public string State { get; set; } = "open";
    public string Author { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<IssueCommentRecord> Comments { get; set; } = [];
}

public sealed class RepositoryMetadata
{
    public string Description { get; set; } = string.Empty;
    public string DefaultBranch { get; set; } = string.Empty;
    public List<IssueRecord> Issues { get; set; } = [];
}

public sealed partial class GitRepositoryService
{
    private const int MaxIssueTitleLength = 200;
    private const int MaxIssueBodyLength = 100_000;
    private const int MaxAuthorLength = 80;
    private const int MaxDescriptionLength = 4_000;

    private static readonly JsonSerializerOptions MetadataJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly string _rootPath;
    private readonly ILogger<GitRepositoryService> _logger;
    private readonly string _defaultAuthor;
    private readonly string _gitExecutable;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _metadataLocks = new(StringComparer.OrdinalIgnoreCase);

    public GitRepositoryService(IConfiguration config, ILogger<GitRepositoryService> logger)
    {
        _logger = logger;

        var configuredPath = config["CodeBank:RepoPath"]
            ?? config["GitStorage:RootPath"]
            ?? Path.Combine(AppContext.BaseDirectory, "data", "repos");

        var configuredAuthor = config["CodeBank:DefaultAuthor"];
        _defaultAuthor = string.IsNullOrWhiteSpace(configuredAuthor) ? "mo" : configuredAuthor.Trim();

        var configuredGitPath = config["CodeBank:GitPath"];
        _gitExecutable = string.IsNullOrWhiteSpace(configuredGitPath)
            ? "git"
            : Environment.ExpandEnvironmentVariables(configuredGitPath.Trim());

        _logger.LogInformation("Step 1 (Init Service): Resolved configured repository path '{ConfiguredPath}'.", configuredPath);
        _logger.LogInformation("Step 1b (Init Service): Using Git executable '{GitExecutable}'.", _gitExecutable);
        _rootPath = Path.GetFullPath(configuredPath);
        Directory.CreateDirectory(_rootPath);
        _logger.LogInformation("Step 2 (Init Service): Ensured repository storage directory exists at '{RootPath}'.", _rootPath);
    }

    public string RootPath => _rootPath;

    [GeneratedRegex(@"^[a-zA-Z0-9._/-]+$")]
    private static partial Regex SafeSegmentRegex();

    private void ValidateSegment(string value, string fieldName)
    {
        _logger.LogDebug("Validating segment '{FieldName}' with value '{Value}'.", fieldName, value);
        if (string.IsNullOrWhiteSpace(value) || value is "." or ".." || !SafeSegmentRegex().IsMatch(value))
        {
            _logger.LogWarning("Validation failed for '{FieldName}' with value '{Value}'.", fieldName, value);
            throw new ArgumentException($"Invalid {fieldName}. Use letters, numbers, dots, underscores, or hyphens.");
        }
    }

    private string GetRepoPath(string owner, string name)
    {
        _logger.LogDebug("Resolving repository path for owner='{Owner}', name='{Name}'.", owner, name);
        ValidateSegment(owner, nameof(owner));
        var cleanName = name.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        ValidateSegment(cleanName, nameof(name));

        var fullPath = Path.GetFullPath(Path.Combine(_rootPath, owner, $"{cleanName}.git"));
        if (!fullPath.StartsWith(_rootPath + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            _logger.LogWarning("Blocked path traversal attempt for owner='{Owner}', name='{Name}', resolved='{FullPath}'.", owner, name, fullPath);
            throw new UnauthorizedAccessException("Repository path escapes storage root.");
        }

        _logger.LogDebug("Resolved safe repository path '{FullPath}'.", fullPath);
        return fullPath;
    }

    private string GetExistingRepoPath(string owner, string name)
    {
        var repoPath = GetRepoPath(owner, name);
        if (!Directory.Exists(repoPath))
            throw new DirectoryNotFoundException($"Repository '{owner}/{name}' was not found.");

        return repoPath;
    }

    private static string GetMetadataPath(string repoPath) => Path.Combine(repoPath, "repo-meta.json");

    private SemaphoreSlim GetMetadataLock(string repoPath) =>
        _metadataLocks.GetOrAdd(repoPath, _ => new SemaphoreSlim(1, 1));

    private async Task<RepositoryMetadata> ReadMetadataAsync(string repoPath, CancellationToken ct)
    {
        var metaPath = GetMetadataPath(repoPath);
        if (!File.Exists(metaPath))
            return new RepositoryMetadata();

        var json = await File.ReadAllTextAsync(metaPath, ct);
        if (string.IsNullOrWhiteSpace(json))
            return new RepositoryMetadata();

        var metadata = JsonSerializer.Deserialize<RepositoryMetadata>(json, MetadataJsonOptions) ?? new RepositoryMetadata();
        metadata.Issues ??= [];
        foreach (var issue in metadata.Issues)
            issue.Comments ??= [];

        return metadata;
    }

    private async Task WriteMetadataAsync(string repoPath, RepositoryMetadata metadata, CancellationToken ct)
    {
        metadata.Issues ??= [];
        foreach (var issue in metadata.Issues)
            issue.Comments ??= [];

        var metaPath = GetMetadataPath(repoPath);
        var tempPath = metaPath + ".tmp";
        var json = JsonSerializer.Serialize(metadata, MetadataJsonOptions);
        await File.WriteAllTextAsync(tempPath, json, ct);
        File.Move(tempPath, metaPath, overwrite: true);
    }

    private string NormalizeAuthor(string? author)
    {
        var value = string.IsNullOrWhiteSpace(author) ? _defaultAuthor : author.Trim();
        if (value.Length > MaxAuthorLength)
            throw new ArgumentException($"Author must be {MaxAuthorLength} characters or fewer.", nameof(author));

        return value;
    }

    private static string NormalizeIssueFilter(string? state)
    {
        if (string.IsNullOrWhiteSpace(state))
            return "all";

        var normalized = state.Trim().ToLowerInvariant();
        if (normalized is not ("open" or "closed" or "all"))
            throw new ArgumentException("Issue filter must be 'open', 'closed', or 'all'.", nameof(state));

        return normalized;
    }

    private static string NormalizeIssueState(string state)
    {
        var normalized = state.Trim().ToLowerInvariant();
        if (normalized is not ("open" or "closed"))
            throw new ArgumentException("Issue state must be 'open' or 'closed'.", nameof(state));

        return normalized;
    }

    private static string NormalizeIssueTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            throw new ArgumentException("Issue title is required.", nameof(title));

        var value = title.Trim();
        if (value.Length > MaxIssueTitleLength)
            throw new ArgumentException($"Issue title must be {MaxIssueTitleLength} characters or fewer.", nameof(title));

        return value;
    }

    private static string NormalizeIssueBody(string? body)
    {
        var value = body?.Trim() ?? string.Empty;
        if (value.Length > MaxIssueBodyLength)
            throw new ArgumentException($"Issue body must be {MaxIssueBodyLength} characters or fewer.", nameof(body));

        return value;
    }

    public async Task<IReadOnlyList<IssueRecord>> GetIssuesAsync(
        string owner,
        string name,
        string? state = null,
        CancellationToken ct = default)
    {
        _logger.LogInformation("Step 1 (GetIssues): Reading issues for '{Owner}/{Name}' with filter '{State}'.", owner, name, state ?? "all");
        var repoPath = GetExistingRepoPath(owner, name);
        var filter = NormalizeIssueFilter(state);
        var metadata = await ReadMetadataAsync(repoPath, ct);

        IEnumerable<IssueRecord> issues = metadata.Issues;
        if (filter is "open" or "closed")
            issues = issues.Where(i => string.Equals(i.State, filter, StringComparison.OrdinalIgnoreCase));

        var ordered = issues
            .OrderByDescending(i => i.CreatedAt)
            .ThenByDescending(i => i.Id)
            .ToList();

        _logger.LogInformation("Step 2 (GetIssues): Returning {Count} issues for '{Owner}/{Name}'.", ordered.Count, owner, name);
        return ordered;
    }

    public async Task<IssueRecord> CreateIssueAsync(
        string owner,
        string name,
        string? title,
        string? body,
        string? author,
        CancellationToken ct = default)
    {
        _logger.LogInformation("Step 1 (CreateIssue): Creating issue for '{Owner}/{Name}'.", owner, name);
        var repoPath = GetExistingRepoPath(owner, name);
        var issueTitle = NormalizeIssueTitle(title);
        var issueBody = NormalizeIssueBody(body);
        var issueAuthor = NormalizeAuthor(author);

        var gate = GetMetadataLock(repoPath);
        await gate.WaitAsync(ct);
        try
        {
            var metadata = await ReadMetadataAsync(repoPath, ct);
            var now = DateTimeOffset.UtcNow;
            var issue = new IssueRecord
            {
                Id = metadata.Issues.Count == 0 ? 1 : metadata.Issues.Max(i => i.Id) + 1,
                Title = issueTitle,
                Body = issueBody,
                State = "open",
                Author = issueAuthor,
                CreatedAt = now,
                UpdatedAt = now
            };

            metadata.Issues.Add(issue);
            await WriteMetadataAsync(repoPath, metadata, ct);
            _logger.LogInformation("Step 2 (CreateIssue): Created issue #{IssueId} for '{Owner}/{Name}'.", issue.Id, owner, name);
            return issue;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IssueRecord> UpdateIssueAsync(
        string owner,
        string name,
        int issueId,
        string? title,
        string? body,
        string? state,
        CancellationToken ct = default)
    {
        _logger.LogInformation("Step 1 (UpdateIssue): Updating issue #{IssueId} for '{Owner}/{Name}'.", issueId, owner, name);
        var repoPath = GetExistingRepoPath(owner, name);

        var gate = GetMetadataLock(repoPath);
        await gate.WaitAsync(ct);
        try
        {
            var metadata = await ReadMetadataAsync(repoPath, ct);
            var issue = metadata.Issues.FirstOrDefault(i => i.Id == issueId)
                ?? throw new KeyNotFoundException($"Issue #{issueId} was not found in '{owner}/{name}'.");

            if (title is not null)
                issue.Title = NormalizeIssueTitle(title);

            if (body is not null)
                issue.Body = NormalizeIssueBody(body);

            if (state is not null)
                issue.State = NormalizeIssueState(state);

            issue.UpdatedAt = DateTimeOffset.UtcNow;
            await WriteMetadataAsync(repoPath, metadata, ct);
            _logger.LogInformation("Step 2 (UpdateIssue): Updated issue #{IssueId} for '{Owner}/{Name}'.", issueId, owner, name);
            return issue;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<IssueCommentRecord>> GetIssueCommentsAsync(
        string owner,
        string name,
        int issueId,
        CancellationToken ct = default)
    {
        _logger.LogInformation("Step 1 (GetIssueComments): Reading comments for issue #{IssueId} in '{Owner}/{Name}'.", issueId, owner, name);
        var repoPath = GetExistingRepoPath(owner, name);
        var metadata = await ReadMetadataAsync(repoPath, ct);
        var issue = metadata.Issues.FirstOrDefault(i => i.Id == issueId)
            ?? throw new KeyNotFoundException($"Issue #{issueId} was not found in '{owner}/{name}'.");

        var comments = issue.Comments
            .OrderBy(c => c.CreatedAt)
            .ThenBy(c => c.Id)
            .ToList();

        _logger.LogInformation("Step 2 (GetIssueComments): Returning {Count} comments for issue #{IssueId}.", comments.Count, issueId);
        return comments;
    }

    public async Task<IssueCommentRecord> AddIssueCommentAsync(
        string owner,
        string name,
        int issueId,
        string? body,
        string? author,
        CancellationToken ct = default)
    {
        _logger.LogInformation("Step 1 (AddIssueComment): Adding comment to issue #{IssueId} in '{Owner}/{Name}'.", issueId, owner, name);
        var repoPath = GetExistingRepoPath(owner, name);

        if (string.IsNullOrWhiteSpace(body))
            throw new ArgumentException("Comment body is required.", nameof(body));

        var commentBody = body.Trim();
        if (commentBody.Length > MaxIssueBodyLength)
            throw new ArgumentException($"Comment body must be {MaxIssueBodyLength} characters or fewer.", nameof(body));

        var commentAuthor = NormalizeAuthor(author);

        var gate = GetMetadataLock(repoPath);
        await gate.WaitAsync(ct);
        try
        {
            var metadata = await ReadMetadataAsync(repoPath, ct);
            var issue = metadata.Issues.FirstOrDefault(i => i.Id == issueId)
                ?? throw new KeyNotFoundException($"Issue #{issueId} was not found in '{owner}/{name}'.");

            var comment = new IssueCommentRecord
            {
                Id = issue.Comments.Count == 0 ? 1 : issue.Comments.Max(c => c.Id) + 1,
                Author = commentAuthor,
                Body = commentBody,
                CreatedAt = DateTimeOffset.UtcNow
            };

            issue.Comments.Add(comment);
            issue.UpdatedAt = comment.CreatedAt;
            await WriteMetadataAsync(repoPath, metadata, ct);
            _logger.LogInformation("Step 2 (AddIssueComment): Added comment #{CommentId} to issue #{IssueId}.", comment.Id, issueId);
            return comment;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<string> MergeBranchIntoMasterAsync(string owner,string name, string sourceBranch,CancellationToken ct = default)
    {
        var bareRepoPath = GetRepoPath(owner, name);
        if (string.IsNullOrWhiteSpace(bareRepoPath) || !Directory.Exists(bareRepoPath))
            throw new DirectoryNotFoundException($"Bare repository not found: {bareRepoPath}");

        if (string.IsNullOrWhiteSpace(sourceBranch))
            throw new ArgumentException("Source branch is required.", nameof(sourceBranch));

        // 1. Perform in-memory 3-way merge against master
        var mergeResult = await RunGitAsync(bareRepoPath, ["merge-tree", "--write-tree", "master", sourceBranch],ct);
        if (mergeResult.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Merge conflict or error when merging '{sourceBranch}' into 'master'.\n" +
                $"Output:\n{mergeResult.StandardOutput}\n{mergeResult.StandardError}");
        }

        string mergedTreeSha = mergeResult.StandardOutput.Trim();
        if (string.IsNullOrEmpty(mergedTreeSha))
            throw new InvalidOperationException("git merge-tree returned an empty tree SHA.");

        // 2. Create a 2-parent merge commit
        string commitMessage = $"Merge {sourceBranch} into master";
        var commitResult = await RunGitAsync(bareRepoPath,["commit-tree",mergedTreeSha,"-p", "master","-p", sourceBranch,"-m", commitMessage],ct);

        if (commitResult.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"git commit-tree failed: {commitResult.StandardError}");
        }

        string newCommitSha = commitResult.StandardOutput.Trim();
        if (string.IsNullOrEmpty(newCommitSha))
            throw new InvalidOperationException("git commit-tree returned an empty commit SHA.");

        // 3. Move refs/heads/master to the new merge commit
        var updateRefResult = await RunGitAsync(bareRepoPath,["update-ref","refs/heads/master",newCommitSha],ct);

        if (updateRefResult.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"git update-ref failed: {updateRefResult.StandardError}");
        }

        // 4. Delete the merged source branch from the bare repository
        string sourceRef = $"refs/heads/{sourceBranch}";
        var deleteRefResult = await RunGitAsync(bareRepoPath,["update-ref","-d",sourceRef],ct);

        if (deleteRefResult.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Merged into master ({newCommitSha}), but failed to delete '{sourceRef}': {deleteRefResult.StandardError}");
        }

        return newCommitSha;
    }

    

    public async Task<RepoSummary> CreateRepositoryAsync(string owner,string name, string? description,string defaultBranch = "main",CancellationToken ct = default)
    {
        _logger.LogInformation("Step 1 (CreateRepo): Starting creation for '{Owner}/{Name}' on branch '{DefaultBranch}'.", owner, name, defaultBranch);
        var repoPath = GetRepoPath(owner, name);

        _logger.LogInformation("Step 2 (CreateRepo): Checking if repository directory '{RepoPath}' already exists.", repoPath);
        if (Directory.Exists(repoPath))
        {
            _logger.LogWarning("Step 2b (CreateRepo): Repository already exists at '{RepoPath}'.", repoPath);
            throw new InvalidOperationException($"Repository '{owner}/{Path.GetFileNameWithoutExtension(repoPath)}' already exists.");
        }

        ValidateSegment(defaultBranch, nameof(defaultBranch));
        Directory.CreateDirectory(repoPath);
        _logger.LogInformation("Step 3 (CreateRepo): Created directory '{RepoPath}'.", repoPath);

        _logger.LogInformation("Step 4 (CreateRepo): Running 'git init --bare --initial-branch={DefaultBranch}' in '{RepoPath}'.", defaultBranch, repoPath);
        var initResult = await RunGitAsync(repoPath, ["init", "--bare", $"--initial-branch={defaultBranch}"], ct);
        if (initResult.ExitCode != 0)
        {
            _logger.LogError("Step 4b (CreateRepo): 'git init' failed with exit code {ExitCode}: {StdErr}", initResult.ExitCode, initResult.StandardError);
            Directory.Delete(repoPath, recursive: true);
            _logger.LogInformation("Step 4c (CreateRepo): Rolled back directory '{RepoPath}'.", repoPath);
            throw new InvalidOperationException($"git init failed: {initResult.StandardError}");
        }

        _logger.LogInformation("Step 5 (CreateRepo): Enabling 'http.receivepack=true' for '{RepoPath}'.", repoPath);
        await RunGitAsync(repoPath, ["config", "http.receivepack", "true"], ct);

        var metaPath = GetMetadataPath(repoPath);
        var metadata = new RepositoryMetadata
        {
            Description = description?.Trim() ?? string.Empty,
            DefaultBranch = defaultBranch
        };
        await WriteMetadataAsync(repoPath, metadata, ct);
        _logger.LogInformation("Step 6 (CreateRepo): Wrote metadata file '{MetaPath}'.", metaPath);

        var summary = await BuildSummaryAsync(repoPath, ct);
        _logger.LogInformation("Step 7 (CreateRepo): Completed repository creation for '{FullName}'.", summary.FullName);
        return summary;
    }

    public async Task<RepoSummary> UpdateRepositoryDescriptionAsync(
        string owner,
        string name,
        string? description,
        CancellationToken ct = default)
    {
        _logger.LogInformation("Step 1 (UpdateDescription): Updating description for '{Owner}/{Name}'.", owner, name);
        var repoPath = GetExistingRepoPath(owner, name);
        var cleanDescription = (description ?? string.Empty).Replace("\r\n", "\n").Trim();
        if (cleanDescription.Length > MaxDescriptionLength)
            throw new ArgumentException($"Description must be {MaxDescriptionLength} characters or fewer.", nameof(description));

        var gate = GetMetadataLock(repoPath);
        await gate.WaitAsync(ct);
        try
        {
            var metadata = await ReadMetadataAsync(repoPath, ct);
            metadata.Description = cleanDescription;
            await WriteMetadataAsync(repoPath, metadata, ct);
        }
        finally
        {
            gate.Release();
        }

        var summary = await BuildSummaryAsync(repoPath, ct);
        _logger.LogInformation("Step 2 (UpdateDescription): Saved description for '{FullName}'.", summary.FullName);
        return summary;
    }

    public async Task<IReadOnlyList<RepoSummary>> ListRepositoriesAsync(
        string? query = null,
        string sort = "updated",
        CancellationToken ct = default)
    {
        _logger.LogInformation("Step 1 (ListRepos): Listing repositories with query='{Query}', sort='{Sort}'.", query ?? "", sort);
        var results = new List<RepoSummary>();
        if (!Directory.Exists(_rootPath))
        {
            _logger.LogWarning("Step 2 (ListRepos): Storage root '{RootPath}' does not exist.", _rootPath);
            return results;
        }

        var repoDirs = Directory.EnumerateDirectories(_rootPath, "*.git", SearchOption.AllDirectories).ToList();
        _logger.LogInformation("Step 2 (ListRepos): Found {Count} '.git' directories under '{RootPath}'.", repoDirs.Count, _rootPath);

        foreach (var gitDir in repoDirs)
        {
            _logger.LogDebug("Step 3 (ListRepos): Building summary for '{GitDir}'.", gitDir);
            results.Add(await BuildSummaryAsync(gitDir, ct));
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            var q = query.Trim();
            results = results
                .Where(r => r.FullName.Contains(q, StringComparison.OrdinalIgnoreCase)
                          || r.Description.Contains(q, StringComparison.OrdinalIgnoreCase))
                .ToList();
            _logger.LogInformation("Step 4 (ListRepos): Filtered to {Count} repositories matching '{Query}'.", results.Count, q);
        }

        var ordered = sort.ToLowerInvariant() switch
        {
            "name" => results.OrderBy(r => r.FullName, StringComparer.OrdinalIgnoreCase).ToList(),
            "size" => results.OrderByDescending(r => r.SizeBytes).ToList(),
            _ => results.OrderByDescending(r => r.LastUpdatedUtc).ToList()
        };

        _logger.LogInformation("Step 5 (ListRepos): Returning {Count} sorted repositories.", ordered.Count);
        return ordered;
    }

    public Task<bool> DeleteRepositoryAsync(string owner, string name)
    {
        _logger.LogInformation("Step 1 (DeleteRepo): Starting deletion for '{Owner}/{Name}'.", owner, name);
        var repoPath = GetRepoPath(owner, name);

        if (!Directory.Exists(repoPath))
        {
            _logger.LogWarning("Step 2 (DeleteRepo): Repository directory '{RepoPath}' not found.", repoPath);
            return Task.FromResult(false);
        }

        _logger.LogInformation("Step 2 (DeleteRepo): Deleting repository directory '{RepoPath}' recursively.", repoPath);
        Directory.Delete(repoPath, recursive: true);
        _logger.LogInformation("Step 3 (DeleteRepo): Deleted '{RepoPath}'.", repoPath);
        return Task.FromResult(true);
    }

    public async Task<IReadOnlyList<string>> GetBranchesAsync(string owner, string name, CancellationToken ct = default)
    {
        _logger.LogInformation("Step 1 (GetBranches): Resolving repository for '{Owner}/{Name}'.", owner, name);
        var repoPath = GetRepoPath(owner, name);

        _logger.LogInformation("Step 2 (GetBranches): Running 'git for-each-ref refs/heads' in '{RepoPath}'.", repoPath);
        var res = await RunGitAsync(repoPath, ["for-each-ref", "--format=%(refname:short)", "refs/heads"], ct);
        if (res.ExitCode != 0)
        {
            _logger.LogWarning("Step 3 (GetBranches): 'git for-each-ref' exited with {ExitCode}: {StdErr}", res.ExitCode, res.StandardError);
            return [];
        }

        var branches = res.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct()
            .ToList();

        _logger.LogInformation("Step 3 (GetBranches): Found {Count} branches for '{Owner}/{Name}'.", branches.Count, owner, name);
        return branches;
    }

    public async Task<IReadOnlyList<CommitDto>> GetLogsAsync(string owner, string name, CancellationToken ct = default)
    {
        _logger.LogInformation("Step 1 (GetLogs): Resolving repository for '{Owner}/{Name}'.", owner, name);
        var repoPath = GetRepoPath(owner, name);

        _logger.LogInformation("Step 2 (GetLogs): Running 'git log --all --stat' in '{RepoPath}'.", repoPath);
        // %x1e starts each record, %x1f separates hash/date/message from the diffstat block.
        var res = await RunGitAsync(
            repoPath,
            ["log", "--all", "--stat=200,160", "--format=%x1e%H%x1f%aI%x1f%B%x1f"],
            ct);

        if (res.ExitCode != 0)
        {
            _logger.LogWarning("Step 3 (GetLogs): 'git log --all --stat' exited with {ExitCode}: {StdErr}", res.ExitCode, res.StandardError);
            return [];
        }

        var commits = new List<CommitDto>();
        string[] records = res.StandardOutput.Split('\x1e', StringSplitOptions.RemoveEmptyEntries);

        foreach (string rawRecord in records)
        {
            string cleaned = rawRecord.TrimStart('\r', '\n');
            if (string.IsNullOrEmpty(cleaned))
                continue;

            // Limit split to 4 parts: hash, date, message, diffstat.
            string[] parts = cleaned.Split('\x1f', 4, StringSplitOptions.None);
            if (parts.Length < 4)
                continue;

            var stats = parts[3].Trim('\r', '\n').TrimEnd();
            var filesChanged = ParseStatCount(stats, @"(\d+) files? changed");
            var insertions = ParseStatCount(stats, @"(\d+) insertions?\(\+\)");
            var deletions = ParseStatCount(stats, @"(\d+) deletions?\(-\)");

            commits.Add(new CommitDto(
                CommitId: parts[0].Trim(),
                Date: DateTimeOffset.Parse(parts[1].Trim(), System.Globalization.CultureInfo.InvariantCulture),
                Message: parts[2].Trim('\r', '\n').TrimEnd(),
                Stats: stats,
                FilesChanged: filesChanged,
                Insertions: insertions,
                Deletions: deletions));
        }

        _logger.LogInformation("Step 3 (GetLogs): Found {Count} commits for '{Owner}/{Name}'.", commits.Count, owner, name);
        return commits;
    }

    private static int ParseStatCount(string stats, string pattern)
    {
        if (string.IsNullOrEmpty(stats))
            return 0;

        var match = Regex.Match(stats, pattern);
        return match.Success && int.TryParse(match.Groups[1].Value, out var value) ? value : 0;
    }

    public async Task<IReadOnlyList<FileHistoryEntryDto>> GetFileHistoryAsync(
        string owner,
        string name,
        string filePath,
        CancellationToken ct = default)
    {
        _logger.LogInformation("Step 1 (GetFileHistory): Resolving history for '{Path}' in '{Owner}/{Name}'.", filePath, owner, name);
        var repoPath = GetExistingRepoPath(owner, name);
        var cleanPath = NormalizeRepoSubPath(filePath);
        if (string.IsNullOrEmpty(cleanPath))
            throw new ArgumentException("File path is required.");

        _logger.LogInformation("Step 2 (GetFileHistory): Running 'git log --all --follow -p -- {Path}' in '{RepoPath}'.", cleanPath, repoPath);
        var res = await RunGitAsync(
            repoPath,
            ["log", "--all", "--follow", "-p", "--format=%x1e%H%x1f%aI%x1f%s%x1f", "--", cleanPath],
            ct);

        if (res.ExitCode != 0)
        {
            _logger.LogWarning("Step 3 (GetFileHistory): 'git log' exited with {ExitCode}: {StdErr}", res.ExitCode, res.StandardError);
            return [];
        }

        var entries = new List<FileHistoryEntryDto>();
        foreach (string rawRecord in res.StandardOutput.Split('\x1e', StringSplitOptions.RemoveEmptyEntries))
        {
            string cleaned = rawRecord.TrimStart('\r', '\n');
            if (string.IsNullOrEmpty(cleaned))
                continue;

            string[] parts = cleaned.Split('\x1f', 4, StringSplitOptions.None);
            if (parts.Length < 4)
                continue;

            entries.Add(new FileHistoryEntryDto(
                CommitId: parts[0].Trim(),
                Date: DateTimeOffset.Parse(parts[1].Trim(), System.Globalization.CultureInfo.InvariantCulture),
                Subject: parts[2].Trim(),
                Patch: parts[3].Trim('\r', '\n')));
        }

        _logger.LogInformation("Step 3 (GetFileHistory): Found {Count} commits touching '{Path}'.", entries.Count, cleanPath);
        return entries;
    }

    public async Task<CommitDetailDto?> GetCommitDetailAsync(
        string owner,
        string name,
        string commitId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(commitId) || !Regex.IsMatch(commitId, @"^[0-9a-fA-F]{4,40}$"))
            throw new ArgumentException("A valid commit id is required.");

        _logger.LogInformation("Step 1 (GetCommitDetail): Resolving commit '{CommitId}' in '{Owner}/{Name}'.", commitId, owner, name);
        var repoPath = GetExistingRepoPath(owner, name);

        _logger.LogInformation("Step 2 (GetCommitDetail): Running 'git show {CommitId}' in '{RepoPath}'.", commitId, repoPath);
        var res = await RunGitAsync(repoPath, ["show", "--no-color", "--no-ext-diff", commitId], ct);

        if (res.ExitCode != 0)
        {
            _logger.LogWarning("Step 3 (GetCommitDetail): 'git show' exited with {ExitCode}: {StdErr}", res.ExitCode, res.StandardError);
            return null;
        }

        _logger.LogInformation("Step 3 (GetCommitDetail): Read {Chars} characters for commit '{CommitId}'.", res.StandardOutput.Length, commitId);
        return new CommitDetailDto(commitId, res.StandardOutput.TrimEnd());
    }

    public async Task<IReadOnlyList<TreeEntry>> GetTreeAsync(
        string owner,
        string name,
        string? reference = null,
        string? path = null,
        CancellationToken ct = default)
    {
        _logger.LogInformation("Step 1 (GetTree): Browsing tree for '{Owner}/{Name}', ref='{Ref}', path='{Path}'.", owner, name, reference ?? "(default)", path ?? "");
        var repoPath = GetRepoPath(owner, name);
        var targetRef = string.IsNullOrWhiteSpace(reference) ? await DetectDefaultBranchAsync(repoPath, ct) : reference.Trim();
        var cleanSubPath = NormalizeRepoSubPath(path);
        var treeSpec = string.IsNullOrEmpty(cleanSubPath) ? targetRef : $"{targetRef}:{cleanSubPath}";

        _logger.LogInformation("Step 2 (GetTree): Running 'git ls-tree {TreeSpec}' in '{RepoPath}'.", treeSpec, repoPath);
        var res = await RunGitAsync(repoPath, ["ls-tree", treeSpec], ct);
        if (res.ExitCode != 0)
        {
            _logger.LogInformation("Step 3 (GetTree): 'git ls-tree {TreeSpec}' returned exit code {ExitCode} (likely empty or unborn branch).", treeSpec, res.ExitCode);
            return [];
        }

        var entries = new List<TreeEntry>();
        foreach (var line in res.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var tabIdx = line.IndexOf('\t');
            if (tabIdx < 0) continue;

            var metaPart = line[..tabIdx].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var entryName = line[(tabIdx + 1)..];
            if (metaPart.Length < 3) continue;

            var entryPath = string.IsNullOrEmpty(cleanSubPath) ? entryName : $"{cleanSubPath}/{entryName}";
            entries.Add(new TreeEntry(metaPart[0], metaPart[1], metaPart[2], entryName, entryPath));
        }

        var ordered = entries
            .OrderBy(e => e.Type == "tree" ? 0 : 1)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _logger.LogInformation("Step 3 (GetTree): Parsed {Count} entries at '{TreeSpec}'.", ordered.Count, treeSpec);
        return ordered;
    }

    public async Task<FileContentResult?> GetFileAsync(
        string owner,
        string name,
        string filePath,
        string? reference = null,
        CancellationToken ct = default)
    {
        _logger.LogInformation("Step 1 (GetFile): Reading blob '{Path}' from '{Owner}/{Name}' at ref='{Ref}'.", filePath, owner, name, reference ?? "(default)");
        var repoPath = GetRepoPath(owner, name);
        var targetRef = string.IsNullOrWhiteSpace(reference) ? await DetectDefaultBranchAsync(repoPath, ct) : reference.Trim();
        var cleanPath = NormalizeRepoSubPath(filePath);
        if (string.IsNullOrEmpty(cleanPath))
        {
            _logger.LogWarning("Step 2 (GetFile): Empty file path after normalization.");
            throw new ArgumentException("File path is required.");
        }

        var spec = $"{targetRef}:{cleanPath}";
        _logger.LogInformation("Step 2 (GetFile): Running 'git show {Spec}' in '{RepoPath}'.", spec, repoPath);
        var res = await RunGitBytesAsync(repoPath, ["show", spec], ct);
        if (res.ExitCode != 0)
        {
            _logger.LogWarning("Step 3 (GetFile): 'git show {Spec}' failed with exit code {ExitCode}.", spec, res.ExitCode);
            return null;
        }

        var sampleLen = Math.Min(res.StandardOutput.Length, 8000);
        var isBinary = res.StandardOutput.AsSpan(0, sampleLen).IndexOf((byte)0) >= 0;
        _logger.LogInformation("Step 3 (GetFile): Read {Bytes} bytes for '{Spec}', isBinary={IsBinary}.", res.StandardOutput.Length, spec, isBinary);

        var text = isBinary
            ? $"[Binary file: {res.StandardOutput.Length} bytes]"
            : Encoding.UTF8.GetString(res.StandardOutput);

        return new FileContentResult(cleanPath, targetRef, isBinary, text);
    }

    public async Task HandleHttpBackendAsync(HttpContext context, CancellationToken ct = default)
    {
        var rawPath = context.Request.Path.Value ?? string.Empty;
        _logger.LogInformation("Step 1 (HttpBackend): Received {Method} request for '{Path}{Query}'.", context.Request.Method, rawPath, context.Request.QueryString);

        var trimmed = rawPath.TrimStart('/');
        var parts = trimmed.Split('/', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
        {
            _logger.LogWarning("Step 2 (HttpBackend): Invalid Git HTTP path '{RawPath}'. Returning 404.", rawPath);
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var owner = parts[0];
        var repoSegment = parts[1];
        var subPath = "/" + parts[2];

        var repoPath = GetRepoPath(owner, repoSegment);
        if (!Directory.Exists(repoPath))
        {
            _logger.LogWarning("Step 2 (HttpBackend): Target repository '{RepoPath}' does not exist. Returning 404.", repoPath);
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var pathInfo = $"/{owner}/{repoSegment}{subPath}";
        _logger.LogInformation("Step 3 (HttpBackend): Configuring 'git http-backend' with PATH_INFO='{PathInfo}', GIT_PROJECT_ROOT='{RootPath}'.", pathInfo, _rootPath);

        var psi = new ProcessStartInfo(_gitExecutable)
        {
            WorkingDirectory = _rootPath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add("http-backend");
        psi.Environment["GIT_PROJECT_ROOT"] = _rootPath;
        psi.Environment["GIT_HTTP_EXPORT_ALL"] = "1";
        psi.Environment["PATH_INFO"] = pathInfo;
        psi.Environment["QUERY_STRING"] = context.Request.QueryString.Value?.TrimStart('?') ?? string.Empty;
        psi.Environment["REQUEST_METHOD"] = context.Request.Method;
        psi.Environment["CONTENT_TYPE"] = context.Request.ContentType ?? string.Empty;
        psi.Environment["REMOTE_USER"] = "localhost-user";

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git http-backend.");
        _logger.LogInformation("Step 4 (HttpBackend): Started 'git http-backend' PID {Pid}.", process.Id);

        var hasBody = context.Request.ContentLength > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding");
        var reqBodyTask = Task.Run(async () =>
        {
            try
            {
                if (hasBody)
                {
                    _logger.LogDebug("Step 5a (HttpBackend): Streaming request body to git stdin.");
                    await context.Request.Body.CopyToAsync(process.StandardInput.BaseStream, ct);
                    await process.StandardInput.BaseStream.FlushAsync(ct);
                }
            }
            finally
            {
                process.StandardInput.Close();
                _logger.LogDebug("Step 5b (HttpBackend): Closed git stdin.");
            }
        }, ct);

        var errTask = process.StandardError.ReadToEndAsync(ct);

        var outStream = process.StandardOutput.BaseStream;
        var headerBuffer = new List<byte>();
        var headerDone = false;
        var statusCode = StatusCodes.Status200OK;

        var singleByte = new byte[1];
        while (!headerDone)
        {
            var read = await outStream.ReadAsync(singleByte, ct);
            if (read == 0) break;
            headerBuffer.Add(singleByte[0]);

            var count = headerBuffer.Count;
            if (count >= 4 &&
                headerBuffer[count - 4] == '\r' && headerBuffer[count - 3] == '\n' &&
                headerBuffer[count - 2] == '\r' && headerBuffer[count - 1] == '\n')
            {
                headerDone = true;
            }
            else if (count >= 2 &&
                headerBuffer[count - 2] == '\n' && headerBuffer[count - 1] == '\n')
            {
                headerDone = true;
            }
        }

        var headerText = Encoding.ASCII.GetString(headerBuffer.ToArray());
        foreach (var line in headerText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim();
            var val = line[(colon + 1)..].Trim();

            if (key.Equals("Status", StringComparison.OrdinalIgnoreCase))
            {
                var codeStr = val.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (int.TryParse(codeStr, out var parsedStatus))
                    statusCode = parsedStatus;
            }
            else
            {
                context.Response.Headers[key] = val;
            }
        }

        context.Response.StatusCode = statusCode;
        _logger.LogInformation("Step 6 (HttpBackend): Forwarding CGI response body with HTTP status {StatusCode}.", statusCode);
        await outStream.CopyToAsync(context.Response.Body, ct);
        await reqBodyTask;
        await process.WaitForExitAsync(ct);
        var stdErr = await errTask;
        _logger.LogInformation("Step 7 (HttpBackend): 'git http-backend' exited with code {ExitCode}.", process.ExitCode);
        if (!string.IsNullOrWhiteSpace(stdErr))
        {
            _logger.LogDebug("Step 7b (HttpBackend): git stderr: {StdErr}", stdErr.Trim());
        }
    }

    private async Task<RepoSummary> BuildSummaryAsync(string repoPath, CancellationToken ct)
    {
        var repoFolderName = Path.GetFileName(repoPath);
        var name = repoFolderName.EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? repoFolderName[..^4]
            : repoFolderName;
        var owner = Path.GetFileName(Path.GetDirectoryName(repoPath)!)!;
        var relativePath = Path.GetDirectoryName(Path.GetRelativePath(_rootPath,repoPath)!)?.Replace('\\', '/');

        var metadata = await ReadMetadataAsync(repoPath, ct);
        var description = metadata.Description ?? string.Empty;
        var defaultBranch = string.IsNullOrWhiteSpace(metadata.DefaultBranch)
            ? await DetectDefaultBranchAsync(repoPath, ct)
            : metadata.DefaultBranch;

        long sizeBytes = 0;
        var lastWrite = Directory.GetLastWriteTimeUtc(repoPath);
        var createdOn = Directory.GetCreationTimeUtc(repoPath);
        
        foreach (var file in Directory.EnumerateFiles(repoPath, "*", SearchOption.AllDirectories))
        {
            var info = new FileInfo(file);
            sizeBytes += info.Length;
            if (info.LastWriteTimeUtc > lastWrite)
                lastWrite = info.LastWriteTimeUtc;
        }

        return new RepoSummary(owner, name, $"{owner}/{name}", description, defaultBranch, sizeBytes, lastWrite, createdOn,$"{relativePath}/{name}" ,repoPath);
    }

    private async Task<string> DetectDefaultBranchAsync(string repoPath, CancellationToken ct)
    {
        var headRes = await RunGitAsync(repoPath, ["symbolic-ref", "--short", "HEAD"], ct);
        if (headRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(headRes.StandardOutput))
            return headRes.StandardOutput.Trim();

        var branchesRes = await RunGitAsync(repoPath, ["for-each-ref", "--format=%(refname:short)", "refs/heads"], ct);
        var first = branchesRes.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();

        return string.IsNullOrWhiteSpace(first) ? "main" : first;
    }

    private static string NormalizeRepoSubPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        var parts = path.Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p is not "." and not "..")
            .ToArray();

        return string.Join("/", parts);
    }

    private async Task<(int ExitCode, string StandardOutput, string StandardError)> RunGitAsync(
        string workingDirectory, string[] args, CancellationToken ct)
    {
        _logger.LogDebug("Executing git [{Args}] in '{WorkingDirectory}'.", string.Join(" ", args), workingDirectory);
        var psi = CreateGitStartInfo(workingDirectory, args);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git process.");

        var outTask = process.StandardOutput.ReadToEndAsync(ct);
        var errTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);

        var exitCode = process.ExitCode;
        var stdOut = await outTask;
        var stdErr = await errTask;
        _logger.LogDebug("Git [{Args}] finished with exit code {ExitCode}.", string.Join(" ", args), exitCode);
        return (exitCode, stdOut, stdErr);
    }

    private async Task<(int ExitCode, byte[] StandardOutput, string StandardError)> RunGitBytesAsync(
        string workingDirectory, string[] args, CancellationToken ct)
    {
        _logger.LogDebug("Executing binary git [{Args}] in '{WorkingDirectory}'.", string.Join(" ", args), workingDirectory);
        var psi = CreateGitStartInfo(workingDirectory, args);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git process.");

        using var ms = new MemoryStream();
        var outTask = process.StandardOutput.BaseStream.CopyToAsync(ms, ct);
        var errTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        await outTask;

        var exitCode = process.ExitCode;
        var bytes = ms.ToArray();
        var stdErr = await errTask;
        _logger.LogDebug("Binary git [{Args}] finished with exit code {ExitCode}, {Bytes} bytes.", string.Join(" ", args), exitCode, bytes.Length);
        return (exitCode, bytes, stdErr);
    }

    private ProcessStartInfo CreateGitStartInfo(string workingDirectory, string[] args)
    {
        var psi = new ProcessStartInfo(_gitExecutable)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        return psi;
    }
}
