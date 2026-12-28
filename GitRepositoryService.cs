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
    string Output,
    bool Truncated = false);

public sealed record GitCommandResult(int ExitCode, string StandardOutput, string StandardError, bool Truncated = false, TimeSpan Duration = default)
{
    public void Deconstruct(out int exitCode, out string standardOutput, out string standardError)
    {
        exitCode = ExitCode;
        standardOutput = StandardOutput;
        standardError = StandardError;
    }
}

public sealed record GitCompareResult(string BaseRef, string HeadRef, string Stat, string Diff, bool Truncated = false);

public sealed record GitSearchHit(string Path, int Line, string Text);

public sealed record GitPickaxeHit(string CommitId, DateTimeOffset Date, string Subject);

public sealed record GitBlameLine(int LineNumber, string CommitId, string Author, DateTimeOffset Date, string Content);

public sealed record GitTagDto(string Name, string Target, string? Subject, DateTimeOffset? Date);

public sealed record GitHealthDto(bool IsBare, string Head, long LooseObjects, string LooseSize, string PackFiles, string SizePack, string? FsckConnectivity);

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

public sealed class PullRequestCommentRecord
{
    public int Id { get; set; }
    public string Author { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class PullRequestRecord
{
    public int Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public string State { get; set; } = "open"; // open | merged | closed
    public string Author { get; set; } = string.Empty;
    public string SourceBranch { get; set; } = string.Empty;
    public string TargetBranch { get; set; } = string.Empty;
    public string? SourceSha { get; set; }
    public string? TargetSha { get; set; }
    public string? MergedCommitSha { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? MergedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public List<PullRequestCommentRecord> Comments { get; set; } = [];
}

public sealed class RepositoryMetadata
{
    public string Description { get; set; } = string.Empty;
    public string DefaultBranch { get; set; } = string.Empty;
    public List<IssueRecord> Issues { get; set; } = [];
    public List<PullRequestRecord> PullRequests { get; set; } = [];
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
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gitMutationLocks = new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan DefaultGitTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LongGitTimeout = TimeSpan.FromMinutes(2);
    private const int MaxGitOutputChars = 2_000_000;
    private const int MaxGitOutputBytes = 20_000_000;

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

    [GeneratedRegex(@"^[a-zA-Z0-9._-]+$")]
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

    private void ValidateRepoName(string value, string fieldName)
    {
        _logger.LogDebug("Validating repo name '{FieldName}' with value '{Value}'.", fieldName, value);
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException($"Invalid {fieldName}.", fieldName);

        var normalized = value.Replace('\\', '/').Trim('/');
        if (string.IsNullOrWhiteSpace(normalized))
            throw new ArgumentException($"Invalid {fieldName}.", fieldName);

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0)
            throw new ArgumentException($"Invalid {fieldName}.", fieldName);

        foreach (var seg in segments)
            ValidateSegment(seg, fieldName);
    }

    private string GetRepoPath(string owner, string name)
    {
        _logger.LogDebug("Resolving repository path for owner='{Owner}', name='{Name}'.", owner, name);
        ValidateSegment(owner, nameof(owner));

        var cleanName = name.Replace('\\', '/').Trim();
        if (cleanName.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            cleanName = cleanName[..^4];
        cleanName = cleanName.Trim('/');

        ValidateRepoName(cleanName, nameof(name));

        var rel = cleanName.Replace('/', Path.DirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(_rootPath, owner, rel + ".git"));
        var rootWithSep = _rootPath.EndsWith(Path.DirectorySeparatorChar)
            ? _rootPath
            : _rootPath + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(rootWithSep, StringComparison.Ordinal))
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

    private SemaphoreSlim GetGitMutationLock(string repoPath) =>
        _gitMutationLocks.GetOrAdd(repoPath, _ => new SemaphoreSlim(1, 1));

    private static void ValidateRefName(string value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException($"{fieldName} is required.", fieldName);
        var v = value.Trim();
        if (v.StartsWith('-') || v.Contains("..") || v.Contains("@{") || v.Contains('\\') || v.Any(char.IsControl) || v.Any(char.IsWhiteSpace))
            throw new ArgumentException($"Invalid {fieldName}.", fieldName);
    }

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

        metadata.PullRequests ??= [];
        foreach (var pr in metadata.PullRequests)
        {
            pr.Comments ??= [];
            pr.State = NormalizePullRequestStateOrDefault(pr.State);
            pr.SourceBranch ??= string.Empty;
            pr.TargetBranch ??= string.Empty;
            pr.Title ??= string.Empty;
            pr.Body ??= string.Empty;
            pr.Author ??= string.Empty;
        }

        return metadata;
    }

    private async Task WriteMetadataAsync(string repoPath, RepositoryMetadata metadata, CancellationToken ct)
    {
        metadata.Issues ??= [];
        foreach (var issue in metadata.Issues)
            issue.Comments ??= [];

        metadata.PullRequests ??= [];
        foreach (var pr in metadata.PullRequests)
            pr.Comments ??= [];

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

    private static string NormalizePullRequestFilter(string? state)
    {
        if (string.IsNullOrWhiteSpace(state))
            return "all";

        var normalized = state.Trim().ToLowerInvariant();
        if (normalized is not ("open" or "closed" or "merged" or "all"))
            throw new ArgumentException("Pull request filter must be 'open', 'closed', 'merged', or 'all'.", nameof(state));

        return normalized;
    }

    private static string NormalizePullRequestState(string state)
    {
        var normalized = state.Trim().ToLowerInvariant();
        if (normalized is not ("open" or "closed" or "merged"))
            throw new ArgumentException("Pull request state must be 'open', 'closed', or 'merged'.", nameof(state));

        return normalized;
    }

    private static string NormalizePullRequestStateOrDefault(string? state)
    {
        if (string.IsNullOrWhiteSpace(state)) return "open";
        var normalized = state.Trim().ToLowerInvariant();
        return normalized is ("open" or "closed" or "merged") ? normalized : "open";
    }

    private static string NormalizePullRequestTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            throw new ArgumentException("Pull request title is required.", nameof(title));

        var value = title.Trim();
        if (value.Length > MaxIssueTitleLength)
            throw new ArgumentException($"Pull request title must be {MaxIssueTitleLength} characters or fewer.", nameof(title));

        return value;
    }

    private static string NormalizePullRequestBody(string? body)
    {
        var value = body?.Trim() ?? string.Empty;
        if (value.Length > MaxIssueBodyLength)
            throw new ArgumentException($"Pull request body must be {MaxIssueBodyLength} characters or fewer.", nameof(body));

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

    private async Task<string?> TryResolveBranchShaAsync(string repoPath, string branch, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(branch)) return null;
        ValidateRefName(branch, nameof(branch));
        var res = await RunGitAsync(repoPath, ["rev-parse", "--verify", $"refs/heads/{branch}^{{commit}}"], ct, readOnly: true);
        if (res.ExitCode != 0) return null;
        var sha = (res.StandardOutput ?? string.Empty).Trim();
        return string.IsNullOrWhiteSpace(sha) ? null : sha;
    }

    public async Task<IReadOnlyList<PullRequestRecord>> GetPullRequestsAsync(string owner, string name, string? state = null, CancellationToken ct = default)
    {
        _logger.LogInformation("Step 1 (GetPullRequests): Reading PRs for '{Owner}/{Name}' with filter '{State}'.", owner, name, state ?? "all");
        var repoPath = GetExistingRepoPath(owner, name);
        var filter = NormalizePullRequestFilter(state);
        var metadata = await ReadMetadataAsync(repoPath, ct);

        IEnumerable<PullRequestRecord> prs = metadata.PullRequests;
        if (filter is "open" or "closed" or "merged")
            prs = prs.Where(p => string.Equals(p.State, filter, StringComparison.OrdinalIgnoreCase));

        var ordered = prs
            .OrderByDescending(p => p.UpdatedAt)
            .ThenByDescending(p => p.Id)
            .ToList();

        _logger.LogInformation("Step 2 (GetPullRequests): Returning {Count} PRs for '{Owner}/{Name}'.", ordered.Count, owner, name);
        return ordered;
    }

    public async Task<PullRequestRecord> GetPullRequestAsync(string owner, string name, int prId, CancellationToken ct = default)
    {
        var repoPath = GetExistingRepoPath(owner, name);
        var metadata = await ReadMetadataAsync(repoPath, ct);
        return metadata.PullRequests.FirstOrDefault(p => p.Id == prId)
            ?? throw new KeyNotFoundException($"Pull request #{prId} was not found in '{owner}/{name}'.");
    }

    public async Task<PullRequestRecord> CreatePullRequestAsync(string owner, string name, string? title, string? body, string? sourceBranch, string? targetBranch, string? author, CancellationToken ct = default)
    {
        _logger.LogInformation("Step 1 (CreatePullRequest): Creating PR for '{Owner}/{Name}'.", owner, name);
        var repoPath = GetExistingRepoPath(owner, name);
        var prTitle = NormalizePullRequestTitle(title);
        var prBody = NormalizePullRequestBody(body);

        if (string.IsNullOrWhiteSpace(sourceBranch)) throw new ArgumentException("Source branch is required.", nameof(sourceBranch));
        if (string.IsNullOrWhiteSpace(targetBranch)) throw new ArgumentException("Target branch is required.", nameof(targetBranch));
        var source = sourceBranch.Trim();
        var target = targetBranch.Trim();
        ValidateRefName(source, nameof(sourceBranch));
        ValidateRefName(target, nameof(targetBranch));
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Source and target branches must differ.");

        var branches = await GetBranchesAsync(owner, name, ct);
        if (!branches.Contains(source, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"Source branch '{source}' was not found.", nameof(sourceBranch));
        if (!branches.Contains(target, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"Target branch '{target}' was not found.", nameof(targetBranch));

        var sourceSha = await TryResolveBranchShaAsync(repoPath, source, ct);
        var targetSha = await TryResolveBranchShaAsync(repoPath, target, ct);

        var gate = GetMetadataLock(repoPath);
        await gate.WaitAsync(ct);
        try
        {
            var metadata = await ReadMetadataAsync(repoPath, ct);
            var now = DateTimeOffset.UtcNow;
            var pr = new PullRequestRecord
            {
                Id = metadata.PullRequests.Count == 0 ? 1 : metadata.PullRequests.Max(p => p.Id) + 1,
                Title = prTitle,
                Body = prBody,
                State = "open",
                Author = NormalizeAuthor(author),
                SourceBranch = source,
                TargetBranch = target,
                SourceSha = sourceSha,
                TargetSha = targetSha,
                CreatedAt = now,
                UpdatedAt = now,
                Comments = []
            };

            metadata.PullRequests.Add(pr);
            await WriteMetadataAsync(repoPath, metadata, ct);
            _logger.LogInformation("Step 2 (CreatePullRequest): Created PR #{PrId} for '{Owner}/{Name}'.", pr.Id, owner, name);
            return pr;
        }
        finally { gate.Release(); }
    }

    public async Task<PullRequestRecord> UpdatePullRequestAsync(string owner, string name, int prId, string? title, string? body, string? state, CancellationToken ct = default)
    {
        var repoPath = GetExistingRepoPath(owner, name);
        var gate = GetMetadataLock(repoPath);
        await gate.WaitAsync(ct);
        try
        {
            var metadata = await ReadMetadataAsync(repoPath, ct);
            var pr = metadata.PullRequests.FirstOrDefault(p => p.Id == prId)
                ?? throw new KeyNotFoundException($"Pull request #{prId} was not found in '{owner}/{name}'.");

            if (title is not null) pr.Title = NormalizePullRequestTitle(title);
            if (body is not null) pr.Body = NormalizePullRequestBody(body);
            if (state is not null)
            {
                var next = NormalizePullRequestState(state);
                if (next == "merged")
                    throw new ArgumentException("Pull request cannot be set to merged manually; use merge.", nameof(state));
                if (pr.State == "merged")
                    throw new InvalidOperationException("Merged pull requests cannot be reopened or closed.");
                pr.State = next;
                pr.ClosedAt = next == "closed" ? DateTimeOffset.UtcNow : null;
                pr.MergedAt = null;
                pr.MergedCommitSha = null;
            }

            pr.UpdatedAt = DateTimeOffset.UtcNow;
            await WriteMetadataAsync(repoPath, metadata, ct);
            return pr;
        }
        finally { gate.Release(); }
    }

    public async Task<IReadOnlyList<PullRequestCommentRecord>> GetPullRequestCommentsAsync(string owner, string name, int prId, CancellationToken ct = default)
    {
        var repoPath = GetExistingRepoPath(owner, name);
        var metadata = await ReadMetadataAsync(repoPath, ct);
        var pr = metadata.PullRequests.FirstOrDefault(p => p.Id == prId)
            ?? throw new KeyNotFoundException($"Pull request #{prId} was not found in '{owner}/{name}'.");
        return pr.Comments.OrderBy(c => c.CreatedAt).ThenBy(c => c.Id).ToList();
    }

    public async Task<PullRequestCommentRecord> AddPullRequestCommentAsync(string owner, string name, int prId, string? body, string? author, CancellationToken ct = default)
    {
        var repoPath = GetExistingRepoPath(owner, name);
        if (string.IsNullOrWhiteSpace(body)) throw new ArgumentException("Comment body is required.", nameof(body));
        var commentBody = body.Trim();
        if (commentBody.Length > MaxIssueBodyLength)
            throw new ArgumentException($"Comment body must be {MaxIssueBodyLength} characters or fewer.", nameof(body));

        var gate = GetMetadataLock(repoPath);
        await gate.WaitAsync(ct);
        try
        {
            var metadata = await ReadMetadataAsync(repoPath, ct);
            var pr = metadata.PullRequests.FirstOrDefault(p => p.Id == prId)
                ?? throw new KeyNotFoundException($"Pull request #{prId} was not found in '{owner}/{name}'.");

            var comment = new PullRequestCommentRecord
            {
                Id = pr.Comments.Count == 0 ? 1 : pr.Comments.Max(c => c.Id) + 1,
                Author = NormalizeAuthor(author),
                Body = commentBody,
                CreatedAt = DateTimeOffset.UtcNow
            };
            pr.Comments.Add(comment);
            pr.UpdatedAt = comment.CreatedAt;
            await WriteMetadataAsync(repoPath, metadata, ct);
            return comment;
        }
        finally { gate.Release(); }
    }

    public async Task<PullRequestRecord> MergePullRequestAsync(string owner, string name, int prId, bool deleteSourceBranch = true, CancellationToken ct = default)
    {
        var repoPath = GetExistingRepoPath(owner, name);

        // Read PR under metadata lock, but do git merge outside metadata lock (git has its own mutation lock).
        PullRequestRecord snapshot;
        var metaGate = GetMetadataLock(repoPath);
        await metaGate.WaitAsync(ct);
        try
        {
            var metadata = await ReadMetadataAsync(repoPath, ct);
            var pr = metadata.PullRequests.FirstOrDefault(p => p.Id == prId)
                ?? throw new KeyNotFoundException($"Pull request #{prId} was not found in '{owner}/{name}'.");
            if (string.Equals(pr.State, "merged", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Pull request #{prId} is already merged.");
            if (string.Equals(pr.State, "closed", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Pull request #{prId} is closed. Reopen it before merging.");
            if (string.IsNullOrWhiteSpace(pr.SourceBranch) || string.IsNullOrWhiteSpace(pr.TargetBranch))
                throw new InvalidOperationException("Pull request branches are missing.");

            // Refresh SHAs for traceability
            pr.SourceSha = await TryResolveBranchShaAsync(repoPath, pr.SourceBranch, ct) ?? pr.SourceSha;
            pr.TargetSha = await TryResolveBranchShaAsync(repoPath, pr.TargetBranch, ct) ?? pr.TargetSha;
            await WriteMetadataAsync(repoPath, metadata, ct);
            snapshot = new PullRequestRecord
            {
                Id = pr.Id,
                SourceBranch = pr.SourceBranch,
                TargetBranch = pr.TargetBranch,
                State = pr.State
            };
        }
        finally { metaGate.Release(); }

        var mergedSha = await MergeBranchAsync(owner, name, snapshot.SourceBranch, snapshot.TargetBranch, deleteSourceBranch, ct);

        await metaGate.WaitAsync(ct);
        try
        {
            var metadata = await ReadMetadataAsync(repoPath, ct);
            var pr = metadata.PullRequests.FirstOrDefault(p => p.Id == prId)
                ?? throw new KeyNotFoundException($"Pull request #{prId} was not found in '{owner}/{name}'.");
            pr.State = "merged";
            pr.MergedCommitSha = mergedSha;
            pr.MergedAt = DateTimeOffset.UtcNow;
            pr.ClosedAt = null;
            pr.UpdatedAt = pr.MergedAt.Value;
            pr.SourceSha = await TryResolveBranchShaAsync(repoPath, pr.SourceBranch, ct) ?? pr.SourceSha;
            // target branch ref now points at merge commit; keep targetSha as the merge commit for convenience
            pr.TargetSha = mergedSha;
            await WriteMetadataAsync(repoPath, metadata, ct);
            return pr;
        }
        finally { metaGate.Release(); }
    }

    public async Task<string> PreviewMergeAsync(string owner, string name, string sourceBranch, string? targetBranch = null, CancellationToken ct = default)
    {
        var repoPath = GetExistingRepoPath(owner, name);
        ValidateRefName(sourceBranch, nameof(sourceBranch));
        var target = string.IsNullOrWhiteSpace(targetBranch) ? "master" : targetBranch.Trim();
        ValidateRefName(target, nameof(targetBranch));

        var mergeResult = await RunGitAsync(repoPath, ["merge-tree", "--write-tree", target, sourceBranch], ct, timeout: LongGitTimeout, readOnly: true);
        if (mergeResult.ExitCode != 0)
            throw new InvalidOperationException($"Merge preview failed: {mergeResult.StandardError}{mergeResult.StandardOutput}");
        return mergeResult.StandardOutput.Trim();
    }

    public async Task<string> MergeBranchIntoMasterAsync(string owner, string name, string sourceBranch, CancellationToken ct = default)
        => await MergeBranchAsync(owner, name, sourceBranch, "master", deleteSourceBranch: true, ct);

    public async Task<string> MergeBranchAsync(string owner, string name, string sourceBranch, string targetBranch = "master", bool deleteSourceBranch = true, CancellationToken ct = default)
    {
        var bareRepoPath = GetExistingRepoPath(owner, name);
        if (string.IsNullOrWhiteSpace(sourceBranch)) throw new ArgumentException("Source branch is required.", nameof(sourceBranch));
        if (string.IsNullOrWhiteSpace(targetBranch)) throw new ArgumentException("Target branch is required.", nameof(targetBranch));
        ValidateRefName(sourceBranch, nameof(sourceBranch));
        ValidateRefName(targetBranch, nameof(targetBranch));
        if (string.Equals(sourceBranch, targetBranch, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Source and target branches must differ.");

        var gate = GetGitMutationLock(bareRepoPath);
        await gate.WaitAsync(ct);
        try
        {
            var mergeResult = await RunGitAsync(bareRepoPath, ["merge-tree", "--write-tree", targetBranch, sourceBranch], ct, timeout: LongGitTimeout);
            if (mergeResult.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Merge conflict or error when merging '{sourceBranch}' into '{targetBranch}'.\n" +
                    $"Output:\n{mergeResult.StandardOutput}\n{mergeResult.StandardError}");
            }

            string mergedTreeSha = mergeResult.StandardOutput.Trim();
            if (string.IsNullOrEmpty(mergedTreeSha))
                throw new InvalidOperationException("git merge-tree returned an empty tree SHA.");

            string commitMessage = $"Merge {sourceBranch} into {targetBranch}";
            var commitResult = await RunGitAsync(bareRepoPath, ["commit-tree", mergedTreeSha, "-p", targetBranch, "-p", sourceBranch, "-m", commitMessage], ct);
            if (commitResult.ExitCode != 0)
                throw new InvalidOperationException($"git commit-tree failed: {commitResult.StandardError}");

            string newCommitSha = commitResult.StandardOutput.Trim();
            if (string.IsNullOrEmpty(newCommitSha))
                throw new InvalidOperationException("git commit-tree returned an empty commit SHA.");

            var targetRef = $"refs/heads/{targetBranch}";
            var updateRefResult = await RunGitAsync(bareRepoPath, ["update-ref", targetRef, newCommitSha], ct);
            if (updateRefResult.ExitCode != 0)
                throw new InvalidOperationException($"git update-ref failed: {updateRefResult.StandardError}");

            if (deleteSourceBranch)
            {
                string sourceRef = $"refs/heads/{sourceBranch}";
                var deleteRefResult = await RunGitAsync(bareRepoPath, ["update-ref", "-d", sourceRef], ct);
                if (deleteRefResult.ExitCode != 0)
                    throw new InvalidOperationException($"Merged into {targetBranch} ({newCommitSha}), but failed to delete '{sourceRef}': {deleteRefResult.StandardError}");
            }

            _logger.LogInformation("Merged '{Source}' into '{Target}' in '{RepoPath}' -> {Sha} (deletedSource={Deleted})", sourceBranch, targetBranch, bareRepoPath, newCommitSha, deleteSourceBranch);
            return newCommitSha;
        }
        finally
        {
            gate.Release();
        }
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
        var res = await RunGitAsync(repoPath, ["for-each-ref", "--format=%(refname:short)", "refs/heads"], ct, readOnly: true);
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
        => await GetLogsAsync(owner, name, reference: null, maxCount: 200, skip: 0, path: null, ct);

    public async Task<IReadOnlyList<CommitDto>> GetLogsAsync(
        string owner,
        string name,
        string? reference,
        int maxCount,
        int skip,
        string? path,
        CancellationToken ct = default)
    {
        _logger.LogInformation("Step 1 (GetLogs): Resolving repository for '{Owner}/{Name}' ref='{Ref}' max={Max} skip={Skip} path='{Path}'.", owner, name, reference ?? "(all)", maxCount, skip, path ?? "");
        var repoPath = GetRepoPath(owner, name);
        maxCount = Math.Clamp(maxCount <= 0 ? 200 : maxCount, 1, 1000);
        skip = Math.Max(0, skip);

        var args = new List<string> { "log" };
        if (string.IsNullOrWhiteSpace(reference)) args.Add("--all"); else { ValidateRefName(reference.Trim(), nameof(reference)); args.Add(reference.Trim()); }
        args.Add($"--max-count={maxCount}");
        if (skip > 0) args.Add($"--skip={skip}");
        args.Add("--date=iso-strict");
        args.Add("--stat=200,160");
        args.Add("--format=%x1e%H%x1f%aI%x1f%B%x1f");
        var cleanPath = NormalizeRepoSubPath(path);
        if (!string.IsNullOrEmpty(cleanPath)) { args.Add("--"); args.Add(cleanPath); }

        var res = await RunGitAsync(repoPath, args.ToArray(), ct, timeout: LongGitTimeout, readOnly: true);
        if (res.ExitCode != 0)
        {
            _logger.LogWarning("Step 3 (GetLogs): git log exited with {ExitCode}: {StdErr}", res.ExitCode, res.StandardError);
            return [];
        }

        var commits = new List<CommitDto>();
        foreach (string rawRecord in res.StandardOutput.Split('\x1e', StringSplitOptions.RemoveEmptyEntries))
        {
            string cleaned = rawRecord.TrimStart('\r', '\n');
            if (string.IsNullOrEmpty(cleaned)) continue;
            string[] parts = cleaned.Split('\x1f', 4, StringSplitOptions.None);
            if (parts.Length < 4) continue;
            var stats = parts[3].Trim('\r', '\n').TrimEnd();
            commits.Add(new CommitDto(
                CommitId: parts[0].Trim(),
                Date: DateTimeOffset.Parse(parts[1].Trim(), System.Globalization.CultureInfo.InvariantCulture),
                Message: parts[2].Trim('\r', '\n').TrimEnd(),
                Stats: stats,
                FilesChanged: ParseStatCount(stats, @"(\d+) files? changed"),
                Insertions: ParseStatCount(stats, @"(\d+) insertions?\(\+\)"),
                Deletions: ParseStatCount(stats, @"(\d+) deletions?\(-\)")));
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
            ct,
            timeout: LongGitTimeout,
            readOnly: true);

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
        var res = await RunGitAsync(repoPath, ["show", "--no-color", "--no-ext-diff", "--format=commit %H%nAuthor: %an <%ae>%nDate: %aI%n%n    %s%n%b", commitId], ct, timeout: LongGitTimeout, readOnly: true);

        if (res.ExitCode != 0)
        {
            _logger.LogWarning("Step 3 (GetCommitDetail): 'git show' exited with {ExitCode}: {StdErr}", res.ExitCode, res.StandardError);
            return null;
        }

        _logger.LogInformation("Step 3 (GetCommitDetail): Read {Chars} characters for commit '{CommitId}' (truncated={Truncated}).", res.StandardOutput.Length, commitId, res.Truncated);
        return new CommitDetailDto(commitId, res.StandardOutput.TrimEnd(), res.Truncated);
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
        var res = await RunGitAsync(repoPath, ["ls-tree", treeSpec], ct, readOnly: true);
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
        var res = await RunGitBytesAsync(repoPath, ["show", spec], ct, readOnly: true);
        if (res.ExitCode != 0)
        {
            _logger.LogWarning("Step 3 (GetFile): 'git show {Spec}' failed with exit code {ExitCode}.", spec, res.ExitCode);
            return null;
        }

        var sampleLen = Math.Min(res.StandardOutput.Length, 8000);
        var isBinary = res.StandardOutput.AsSpan(0, sampleLen).IndexOf((byte)0) >= 0;
        _logger.LogInformation("Step 3 (GetFile): Read {Bytes} bytes for '{Spec}', isBinary={IsBinary}, truncated={Truncated}.", res.StandardOutput.Length, spec, isBinary, res.Truncated);

        string text;
        if (isBinary)
            text = $"[Binary file: {res.StandardOutput.Length} bytes{(res.Truncated ? ", truncated" : "")}]";
        else
        {
            text = Encoding.UTF8.GetString(res.StandardOutput);
            if (res.Truncated) text += "\n[output truncated]";
        }

        return new FileContentResult(cleanPath, targetRef, isBinary, text);
    }

    public async Task HandleHttpBackendAsync(HttpContext context, CancellationToken ct = default)
    {
        var rawPath = context.Request.Path.Value ?? string.Empty;
        _logger.LogInformation("Step 1 (HttpBackend): Received {Method} request for '{Path}{Query}'.", context.Request.Method, rawPath, context.Request.QueryString);

        var trimmed = rawPath.TrimStart('/');
        var parts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
        {
            _logger.LogWarning("Step 2 (HttpBackend): Invalid Git HTTP path '{RawPath}'. Returning 404.", rawPath);
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var owner = parts[0];
        var gitIndex = Array.FindIndex(parts, 1, p => p.EndsWith(".git", StringComparison.OrdinalIgnoreCase));
        if (gitIndex < 1)
        {
            _logger.LogWarning("Step 2 (HttpBackend): Missing .git segment in '{RawPath}'. Returning 404.", rawPath);
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var repoSegment = string.Join('/', parts.Skip(1).Take(gitIndex));
        var restParts = parts.Skip(gitIndex + 1).ToArray();
        if (restParts.Length == 0)
        {
            _logger.LogWarning("Step 2 (HttpBackend): Missing git service path in '{RawPath}'. Returning 404.", rawPath);
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        var subPath = "/" + string.Join('/', restParts);

        var repoPath = GetRepoPath(owner, repoSegment);
        if (!Directory.Exists(repoPath))
        {
            _logger.LogWarning("Step 2 (HttpBackend): Target repository '{RepoPath}' does not exist. Returning 404.", repoPath);
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var pathInfo = context.Request.Path.Value ?? rawPath;
        _logger.LogInformation("Step 3 (HttpBackend): Configuring 'git http-backend' with PATH_INFO='{PathInfo}', GIT_PROJECT_ROOT='{RootPath}' (repo='{Owner}/{Repo}').", pathInfo, _rootPath, owner, repoSegment);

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
        var relativeRepoPath = Path.GetRelativePath(_rootPath, repoPath).Replace('\\', '/');
        // relativeRepoPath like "owner/name.git" or "owner/sub/name.git"
        var relNoGit = relativeRepoPath.EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? relativeRepoPath[..^4]
            : relativeRepoPath;
        var relParts = relNoGit.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var owner = relParts.Length > 0 ? relParts[0] : Path.GetFileName(Path.GetDirectoryName(repoPath)!)!;
        var name = relParts.Length > 1 ? string.Join('/', relParts.Skip(1)) : Path.GetFileName(repoPath);
        if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        var relativePath = owner;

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
        var headRes = await RunGitAsync(repoPath, ["symbolic-ref", "--short", "HEAD"], ct, readOnly: true);
        if (headRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(headRes.StandardOutput))
            return headRes.StandardOutput.Trim();

        var branchesRes = await RunGitAsync(repoPath, ["for-each-ref", "--format=%(refname:short)", "refs/heads"], ct, readOnly: true);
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

    public async Task<GitCompareResult> CompareAsync(string owner, string name, string @base, string head, CancellationToken ct = default)
    {
        var repoPath = GetExistingRepoPath(owner, name);
        ValidateRefName(@base, nameof(@base));
        ValidateRefName(head, nameof(head));
        var range = $"{@base}..{head}";
        var stat = await RunGitAsync(repoPath, ["diff", "--no-color", "--no-ext-diff", "--stat=200,160", range], ct, timeout: LongGitTimeout, readOnly: true);
        if (stat.ExitCode != 0)
        {
            var msg = (stat.StandardError + stat.StandardOutput).Trim();
            if (msg.Contains("unknown revision", StringComparison.OrdinalIgnoreCase) || msg.Contains("bad revision", StringComparison.OrdinalIgnoreCase))
                return new GitCompareResult(@base, head, string.Empty, string.Empty, false);
            throw new ArgumentException($"Unable to compare '{range}': {msg}");
        }
        var diff = await RunGitAsync(repoPath, ["diff", "--no-color", "--no-ext-diff", "--unified=3", range], ct, timeout: LongGitTimeout, readOnly: true);
        if (diff.ExitCode != 0)
        {
            var msg = (diff.StandardError + diff.StandardOutput).Trim();
            if (msg.Contains("unknown revision", StringComparison.OrdinalIgnoreCase) || msg.Contains("bad revision", StringComparison.OrdinalIgnoreCase))
                return new GitCompareResult(@base, head, stat.StandardOutput.TrimEnd(), string.Empty, stat.Truncated);
            throw new ArgumentException($"Unable to compare '{range}': {msg}");
        }
        return new GitCompareResult(@base, head, stat.StandardOutput.TrimEnd(), diff.StandardOutput.TrimEnd(), diff.Truncated || stat.Truncated);
    }

    public async Task<IReadOnlyList<GitSearchHit>> SearchAsync(string owner, string name, string query, string? reference = null, int maxResults = 200, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new ArgumentException("Search query is required.", nameof(query));
        var repoPath = GetExistingRepoPath(owner, name);
        var q = query.Trim();
        if (q.StartsWith('-')) throw new ArgumentException("Search query may not start with '-'.", nameof(query));
        maxResults = Math.Clamp(maxResults <= 0 ? 200 : maxResults, 1, 1000);
        string targetRef = string.IsNullOrWhiteSpace(reference) ? await DetectDefaultBranchAsync(repoPath, ct) : reference.Trim();
        ValidateRefName(targetRef, nameof(reference));
        var res = await RunGitAsync(repoPath, ["grep", "-n", "-I", "--line-number", "--no-color", "-F", "-e", q, targetRef], ct, timeout: LongGitTimeout, readOnly: true);
        if (res.ExitCode != 0 && string.IsNullOrWhiteSpace(res.StandardOutput)) return [];
        var hits = new List<GitSearchHit>();
        foreach (var line in res.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            // format: ref:path:line:text
            var m = Regex.Match(line, @"^[^:]+:(?<path>.+?):(?<line>\d+):(?<text>.*)$");
            if (!m.Success) continue;
            hits.Add(new GitSearchHit(m.Groups["path"].Value, int.Parse(m.Groups["line"].Value), m.Groups["text"].Value.TrimEnd('\r')));
            if (hits.Count >= maxResults) break;
        }
        return hits;
    }

    public async Task<IReadOnlyList<GitPickaxeHit>> PickaxeAsync(string owner, string name, string query, string? reference = null, int maxResults = 100, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new ArgumentException("Search query is required.", nameof(query));
        var repoPath = GetExistingRepoPath(owner, name);
        var q = query.Trim();
        maxResults = Math.Clamp(maxResults <= 0 ? 100 : maxResults, 1, 500);
        var args = new List<string> { "log" };
        if (string.IsNullOrWhiteSpace(reference)) args.Add("--all"); else { ValidateRefName(reference.Trim(), nameof(reference)); args.Add(reference.Trim()); }
        args.AddRange(["--format=%H%x1f%aI%x1f%s", $"-S{q}", $"-n{maxResults}"]);
        var res = await RunGitAsync(repoPath, args.ToArray(), ct, timeout: LongGitTimeout, readOnly: true);
        if (res.ExitCode != 0) return [];
        var hits = new List<GitPickaxeHit>();
        foreach (var line in res.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('\x1f', 3);
            if (parts.Length < 3) continue;
            hits.Add(new GitPickaxeHit(parts[0].Trim(), DateTimeOffset.Parse(parts[1].Trim(), System.Globalization.CultureInfo.InvariantCulture), parts[2].TrimEnd()));
        }
        return hits;
    }

    public async Task<IReadOnlyList<GitBlameLine>> BlameAsync(string owner, string name, string filePath, string? reference = null, CancellationToken ct = default)
    {
        var repoPath = GetExistingRepoPath(owner, name);
        var cleanPath = NormalizeRepoSubPath(filePath);
        if (string.IsNullOrEmpty(cleanPath)) throw new ArgumentException("File path is required.", nameof(filePath));
        string targetRef = string.IsNullOrWhiteSpace(reference) ? await DetectDefaultBranchAsync(repoPath, ct) : reference.Trim();
        ValidateRefName(targetRef, nameof(reference));
        var res = await RunGitAsync(repoPath, ["blame", "--line-porcelain", targetRef, "--", cleanPath], ct, timeout: LongGitTimeout, readOnly: true);
        if (res.ExitCode != 0) throw new ArgumentException($"Unable to blame '{cleanPath}': {res.StandardError}".Trim());
        var lines = new List<GitBlameLine>();
        string? sha = null; string author = ""; DateTimeOffset date = DateTimeOffset.MinValue; int finalLine = 0;
        foreach (var raw in res.StandardOutput.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (string.IsNullOrEmpty(line)) continue;
            if (sha is null)
            {
                var m = Regex.Match(line, @"^([0-9a-f]{7,40})\s+\d+\s+(\d+)");
                if (m.Success) { sha = m.Groups[1].Value; finalLine = int.Parse(m.Groups[2].Value); }
                continue;
            }
            if (line.StartsWith("author ", StringComparison.Ordinal)) author = line[7..];
            else if (line.StartsWith("author-time ", StringComparison.Ordinal) && long.TryParse(line[12..], out var ts)) date = DateTimeOffset.FromUnixTimeSeconds(ts);
            else if (line.StartsWith('\t'))
            {
                lines.Add(new GitBlameLine(finalLine, sha, author, date, line[1..]));
                sha = null; author = ""; date = DateTimeOffset.MinValue; finalLine = 0;
            }
        }
        return lines;
    }

    public async Task<IReadOnlyList<GitTagDto>> GetTagsAsync(string owner, string name, CancellationToken ct = default)
    {
        var repoPath = GetExistingRepoPath(owner, name);
        // Use tab (%09) as separator (ref names cannot contain control chars). Include dereferenced fields for annotated tags.
        const string fmt = "%(refname:short)%09%(*objectname:short)%09%(objectname:short)%09%(*creatordate:iso-strict)%09%(creatordate:iso-strict)%09%(*subject)%09%(subject)";
        var res = await RunGitAsync(
            repoPath,
            ["for-each-ref", "--sort=-creatordate", $"--format={fmt}", "refs/tags"],
            ct,
            readOnly: true);

        if (res.ExitCode != 0)
        {
            var err = (res.StandardError ?? string.Empty).Trim();
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? "git for-each-ref refs/tags failed." : err);
        }

        var tags = new List<GitTagDto>();
        foreach (var raw in (res.StandardOutput ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) continue;

            // Prefer tab separator; fall back to unit separator for robustness.
            var parts = line.Contains('\t') ? line.Split('\t') : line.Split('\x1f');
            if (parts.Length < 1) continue;

            var tagName = parts[0].Trim();
            if (string.IsNullOrWhiteSpace(tagName)) continue;

            string deref = parts.Length > 1 ? parts[1].Trim() : string.Empty;
            string obj = parts.Length > 2 ? parts[2].Trim() : string.Empty;
            string target = !string.IsNullOrWhiteSpace(deref) ? deref : obj;

            // Defensive fallback for unexpected formats.
            if (string.IsNullOrWhiteSpace(target) && parts.Length == 2)
                target = parts[1].Trim();

            DateTimeOffset? dt = null;
            string dateRaw = parts.Length > 3 ? parts[3].Trim() : string.Empty;
            if (string.IsNullOrWhiteSpace(dateRaw) && parts.Length > 4)
                dateRaw = parts[4].Trim();
            if (!string.IsNullOrWhiteSpace(dateRaw) && DateTimeOffset.TryParse(dateRaw, out var parsed))
                dt = parsed;

            // Prefer dereferenced (commit) subject, then tag subject; join remainder defensively.
            string subject = string.Empty;
            if (parts.Length > 6)
                subject = string.Join("\t", parts.Skip(6)).Trim();
            if (string.IsNullOrWhiteSpace(subject) && parts.Length > 5)
                subject = parts[5].Trim();
            if (string.IsNullOrWhiteSpace(subject) && parts.Length > 6)
                subject = parts[6].Trim();

            tags.Add(new GitTagDto(
                tagName,
                target,
                string.IsNullOrWhiteSpace(subject) ? null : subject,
                dt));
        }

        return tags;
    }

    public async Task<GitTagDto> CreateTagAsync(string owner, string name, string tagName, string? reference = null, string? message = null, CancellationToken ct = default)
    {
        var repoPath = GetExistingRepoPath(owner, name);
        ValidateRefName(tagName, nameof(tagName));

        if (string.IsNullOrWhiteSpace(reference))
            throw new ArgumentException("Commit hash (ref) is required to create a tag.", nameof(reference));

        var target = reference.Trim();
        if (!Regex.IsMatch(target, "^[0-9a-fA-F]{7,40}$"))
            throw new ArgumentException("Commit hash must be a valid git commit SHA (7-40 hex characters).", nameof(reference));

        var gate = GetGitMutationLock(repoPath);
        await gate.WaitAsync(ct);
        try
        {
            // Resolve/validate the commit exists in this repo.
            var resolve = await RunGitAsync(repoPath, ["rev-parse", "--verify", $"{target}^{{commit}}"], ct, readOnly: true);
            if (resolve.ExitCode != 0)
            {
                var err = (resolve.StandardError ?? string.Empty).Trim();
                throw new ArgumentException(string.IsNullOrWhiteSpace(err)
                    ? $"Commit '{target}' was not found in this repository."
                    : $"Commit '{target}' was not found: {err}", nameof(reference));
            }
            var resolvedCommit = (resolve.StandardOutput ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(resolvedCommit))
                resolvedCommit = target;

            var args = new List<string> { "tag" };
            if (!string.IsNullOrWhiteSpace(message))
            {
                args.Add("-a");
                args.Add(tagName);
                args.Add("-m");
                args.Add(message.Trim());
            }
            else
            {
                args.Add(tagName);
            }
            args.Add(resolvedCommit);

            var res = await RunGitAsync(repoPath, args.ToArray(), ct);
            if (res.ExitCode != 0)
            {
                var err = (res.StandardError ?? string.Empty).Trim();
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? "git tag failed." : $"git tag failed: {err}");
            }

            var tags = await GetTagsAsync(owner, name, ct);
            return tags.FirstOrDefault(t => string.Equals(t.Name, tagName, StringComparison.Ordinal))
                ?? new GitTagDto(tagName, resolvedCommit, message, DateTimeOffset.UtcNow);
        }
        finally { gate.Release(); }
    }

    public async Task<GitHealthDto> GetHealthAsync(string owner, string name, bool runFsck, CancellationToken ct = default)
    {
        var repoPath = GetExistingRepoPath(owner, name);
        var isBare = (await RunGitAsync(repoPath, ["rev-parse", "--is-bare-repository"], ct, readOnly: true)).StandardOutput.Trim();
        var head = (await RunGitAsync(repoPath, ["symbolic-ref", "--short", "HEAD"], ct, readOnly: true)).StandardOutput.Trim();
        var count = await RunGitAsync(repoPath, ["count-objects", "-vH"], ct, readOnly: true);
        string looseObjects = "", looseSize = "", packFiles = "", sizePack = "";
        foreach (var line in count.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = line.Split(':', 2); if (p.Length != 2) continue;
            var k = p[0].Trim(); var v = p[1].Trim();
            if (k == "count") looseObjects = v; else if (k == "size") looseSize = v; else if (k == "in-pack") packFiles = v; else if (k == "size-pack") sizePack = v;
        }
        string? fsck = null;
        if (runFsck)
        {
            var r = await RunGitAsync(repoPath, ["fsck", "--connectivity-only", "--no-progress"], ct, timeout: LongGitTimeout, readOnly: true);
            fsck = (r.StandardOutput + "\n" + r.StandardError).Trim();
            if (string.IsNullOrWhiteSpace(fsck)) fsck = r.ExitCode == 0 ? "ok" : $"exit {r.ExitCode}";
        }
        return new GitHealthDto(string.Equals(isBare, "true", StringComparison.OrdinalIgnoreCase), string.IsNullOrWhiteSpace(head) ? "(unknown)" : head, long.TryParse(looseObjects, out var lo) ? lo : 0, looseSize, packFiles, sizePack, fsck);
    }

    public async Task<byte[]> ArchiveZipAsync(string owner, string name, string? reference = null, CancellationToken ct = default)
    {
        var repoPath = GetExistingRepoPath(owner, name);
        string targetRef = string.IsNullOrWhiteSpace(reference) ? await DetectDefaultBranchAsync(repoPath, ct) : reference.Trim();
        ValidateRefName(targetRef, nameof(reference));
        var res = await RunGitBytesAsync(repoPath, ["archive", "--format=zip", targetRef], ct, timeout: LongGitTimeout, maxBytes: 100_000_000, readOnly: true);
        if (res.ExitCode != 0) throw new ArgumentException($"Unable to create archive for '{targetRef}': {res.StandardError}".Trim());
        if (res.Truncated) throw new InvalidOperationException("Archive exceeded size limit.");
        return res.StandardOutput;
    }
    private async Task<GitCommandResult> RunGitAsync(
        string workingDirectory,
        string[] args,
        CancellationToken ct,
        TimeSpan? timeout = null,
        int maxOutputChars = MaxGitOutputChars,
        bool readOnly = false)
    {
        var sw = Stopwatch.StartNew();
        var effectiveTimeout = timeout ?? DefaultGitTimeout;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(effectiveTimeout);

        _logger.LogDebug("git start [{Args}] in '{WorkingDirectory}' (timeout {Timeout}s, readOnly={ReadOnly}).", string.Join(" ", args), workingDirectory, effectiveTimeout.TotalSeconds, readOnly);
        var psi = CreateGitStartInfo(workingDirectory, args, readOnly);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git process.");

        var stdOut = new StringBuilder();
        var stdErr = new StringBuilder();
        var outTruncated = false;
        var errTruncated = false;

        var outTask = ReadStreamCappedAsync(process.StandardOutput, stdOut, maxOutputChars, () => outTruncated = true, timeoutCts.Token);
        var errTask = ReadStreamCappedAsync(process.StandardError, stdErr, 64_000, () => errTruncated = true, timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
            await Task.WhenAll(outTask, errTask);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKillProcess(process);
            throw new TimeoutException($"git {args.FirstOrDefault() ?? "command"} timed out after {effectiveTimeout.TotalSeconds:0}s.");
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            throw;
        }

        sw.Stop();
        if (outTruncated) stdOut.AppendLine().Append("[output truncated]");
        if (errTruncated) stdErr.AppendLine().Append("[stderr truncated]");
        _logger.LogDebug("git done [{Cmd}] exit={ExitCode} ms={Ms} truncated={Truncated}", args.FirstOrDefault() ?? "git", process.ExitCode, sw.ElapsedMilliseconds, outTruncated);
        return new GitCommandResult(process.ExitCode, stdOut.ToString(), stdErr.ToString(), outTruncated, sw.Elapsed);
    }

    private async Task<(int ExitCode, byte[] StandardOutput, string StandardError, bool Truncated)> RunGitBytesAsync(
        string workingDirectory,
        string[] args,
        CancellationToken ct,
        TimeSpan? timeout = null,
        int maxBytes = MaxGitOutputBytes,
        bool readOnly = false)
    {
        var effectiveTimeout = timeout ?? LongGitTimeout;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(effectiveTimeout);

        _logger.LogDebug("git(bytes) start [{Args}] in '{WorkingDirectory}'.", string.Join(" ", args), workingDirectory);
        var psi = CreateGitStartInfo(workingDirectory, args, readOnly);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git process.");

        using var ms = new MemoryStream();
        var truncated = false;
        var outTask = CopyStreamCappedAsync(process.StandardOutput.BaseStream, ms, maxBytes, () => truncated = true, timeoutCts.Token);
        var errTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
            await outTask;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKillProcess(process);
            throw new TimeoutException($"git {args.FirstOrDefault() ?? "command"} timed out after {effectiveTimeout.TotalSeconds:0}s.");
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            throw;
        }

        var stdErr = await errTask;
        _logger.LogDebug("git(bytes) done [{Cmd}] exit={ExitCode} bytes={Bytes} truncated={Truncated}", args.FirstOrDefault() ?? "git", process.ExitCode, ms.Length, truncated);
        return (process.ExitCode, ms.ToArray(), stdErr, truncated);
    }

    private static async Task ReadStreamCappedAsync(StreamReader reader, StringBuilder target, int maxChars, Action markTruncated, CancellationToken ct)
    {
        var buffer = new char[8192];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
            if (read <= 0) break;
            var remaining = maxChars - target.Length;
            if (remaining <= 0)
            {
                markTruncated();
                // drain to let process exit
                while (await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), ct) > 0) { markTruncated(); }
                break;
            }
            target.Append(buffer, 0, Math.Min(read, remaining));
            if (read > remaining) markTruncated();
        }
    }

    private static async Task CopyStreamCappedAsync(Stream source, MemoryStream target, int maxBytes, Action markTruncated, CancellationToken ct)
    {
        var buffer = new byte[81920];
        while (true)
        {
            var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
            if (read <= 0) break;
            var remaining = maxBytes - (int)target.Length;
            if (remaining <= 0)
            {
                markTruncated();
                while (await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct) > 0) { markTruncated(); }
                break;
            }
            target.Write(buffer, 0, Math.Min(read, remaining));
            if (read > remaining) markTruncated();
        }
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch { }
    }

    private ProcessStartInfo CreateGitStartInfo(string workingDirectory, string[] args, bool readOnly = false)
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
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GIT_OPTIONAL_LOCKS"] = readOnly ? "1" : "0";
        return psi;
    }
}
