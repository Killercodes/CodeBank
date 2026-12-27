# CodeBank

A small local Git server for personal projects. Bare repositories live on disk,
the REST API manages them, and a static frontend provides repository browsing,
commit history, and a lightweight issue tracker.

## Features

- Create, list, search, sort, and delete bare Git repositories.
- **God mode** (`?god=true`): inline-edit a repository's description on the index
  page — multi-line (Enter inserts a newline) and saved automatically when the
  field loses focus.
- Clone/fetch/push over HTTP using `git http-backend`.
- Browse branches, file trees, and file contents with syntax highlighting.
- **Commits** tab: shows all commits across branches with message, date, and a
  per-commit diffstat (`git log --all --stat`) listing changed files and totals.
  Expanding *N files changed* lists the files; clicking one opens it in the Code
  tab. Clicking the short commit ID shows the output of `git show <commitId>`
  inline, below the file list.
- **File history** (optional): the Code tab's **History** button runs
  `git log --all --follow -p -- <path>` and lists the commits touching the file,
  with each commit's patch.
- **Issues** tab: open, filter, close/reopen, and comment on issues. Issues are
  stored inside each repository's `repo-meta.json`.
- Light/dark theme, responsive layout, and resizable code/tree splitter.

## Run

```bash
dotnet run
# UI:    http://localhost:8080
# clone: git clone http://localhost:8080/<owner>/<repo>.git
```

Configuration lives in `appsettings.json` under `CodeBank`:

| Setting | Default | Purpose |
| --- | --- | --- |
| `RepoPath` | `./repos` | Root folder for bare repositories |
| `Host` | `localhost` | Kestrel bind host |
| `Port` | `8080` | Kestrel bind port |
| `LogsPath` | `./logs` | Daily file logs |
| `DefaultAuthor` | `mo` | Author shown on issues/comments |
| `GitPath` | `git` | Full path to `git.exe` (or `git` to use `PATH`); environment variables like `%ProgramFiles%` are expanded |

Repositories are stored as `<RepoPath>/<owner>/<name>.git`.

## Repository metadata

Each repository owns a `repo-meta.json` file inside its bare repository folder.
Existing installations are backward compatible: missing `Issues` means no issues.

```json
{
  "Description": "Demo repository",
  "DefaultBranch": "master",
  "Issues": [
    {
      "Id": 1,
      "Title": "First issue",
      "Body": "Details...",
      "State": "open",
      "Author": "mo",
      "CreatedAt": "2026-12-14T10:00:00+00:00",
      "UpdatedAt": "2026-12-14T10:05:00+00:00",
      "Comments": [
        {
          "Id": 1,
          "Author": "mo",
          "Body": "A comment",
          "CreatedAt": "2026-12-14T10:05:00+00:00"
        }
      ]
    }
  ]
}
```

Writes are serialized per repository and use a temporary file + atomic replace so
concurrent issue updates cannot leave a partially written metadata file.
Descriptions are trimmed, capped at 4,000 characters, and stored with `\n` line
breaks (CRLF is normalized).

## HTTP API

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/repos?q=&sort=updated\|name\|size` | List repositories |
| `POST` | `/api/repos` | Create a bare repository |
| `DELETE` | `/api/repos/{owner}/{name}?god=true` | Delete a repository |
| `PATCH` | `/api/repos/{owner}/{name}?god=true` | Update repository description (`{ description }`) |
| `POST` | `/api/merge` | Merge a branch into `master` |
| `GET` | `/api/repos/{owner}/{name}/branches` | List branches |
| `GET` | `/api/repos/{owner}/{name}/commits` | List commits across branches with diffstat |
| `GET` | `/api/repos/{owner}/{name}/commits/{sha}` | `git show <sha>` output for one commit |
| `GET` | `/api/repos/{owner}/{name}/file-history?path=` | `git log --all --follow -p` for one file |
| `GET` | `/api/repos/{owner}/{name}/tree?ref=&path=` | List a tree |
| `GET` | `/api/repos/{owner}/{name}/blob?ref=&path=` | Read a file |
| `GET` | `/api/repos/{owner}/{name}/issues?state=open\|closed\|all` | List issues |
| `POST` | `/api/repos/{owner}/{name}/issues` | Create issue (`{ title, body }`) |
| `PATCH` | `/api/repos/{owner}/{name}/issues/{id}` | Edit/close/reopen an issue |
| `GET` | `/api/repos/{owner}/{name}/issues/{id}/comments` | List comments |
| `POST` | `/api/repos/{owner}/{name}/issues/{id}/comments` | Add a comment (`{ body }`) |

The Issues tab uses `POST`/`PATCH` and comments through the same endpoints.

## Notes and limitations

- There is no authentication. Intended for `localhost`/trusted LAN use.
- Repository deletion and description updates additionally require `?god=true`.
- Merges always target `master`, then delete the merged source branch.
- `git` must be installed. Point `CodeBank:GitPath` at `git.exe`, or set it to
  `git` and ensure the executable is on `PATH`.
- If `CodeBank:GitPath` is left out, the service falls back to `git` on `PATH`.
