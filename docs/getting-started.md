# Getting started

This repository ships six read-only .NET tools that retrieve Azure DevOps work-item, pull-request, pipeline, Wiki, and sprint context as stable JSON for humans and AI agents, and four write tools that act in Azure DevOps on your behalf, each write after you approve it. The read tools never edit Azure DevOps, vote, reply to reviews, or write credentials to files or output. They never retrieve arbitrary repository content: only one selected Wiki-backed Markdown file may be read through the exact Wiki Git-path handoff. The write tools open, change, merge, abandon and reactivate pull requests; create work items and change them; add comments (a work-item discussion comment, a pull-request thread, general or attached to lines, or a reply in a pull-request thread, optionally with uploaded files) and edit your own; resolve and reopen pull-request threads; requeue a pull request's build policies; set your vote on a pull request; start and cancel pipeline runs; and approve or reject the approval a stage waits for. Files attached to a work-item comment are also added to the work item's Attachments. The write tools never delete comments, work items, pull requests or branches, except a merged pull request's source branch with `pr merge --delete-source-branch` (see [Writing comments](writing.md#writing-comments), [Editing comments](writing.md#editing-comments), [Creating pull requests](writing.md#creating-pull-requests), [Changing a pull request](writing.md#changing-a-pull-request), [Merging, abandoning and reactivating](writing.md#merging-abandoning-and-reactivating), [Creating work items](writing.md#creating-work-items), [Changing a work item](writing.md#changing-a-work-item), [Resolving and reopening threads](writing.md#resolving-and-reopening-threads), [Requeueing builds and voting](writing.md#requeueing-builds-and-voting) and [Running pipelines and approving stages](writing.md#running-pipelines-and-approving-stages)).

## Tools

`ado-read` is the umbrella tool and contains every feature. Five slice tools each contain one feature, so an agent or a team can install only what it needs. Every read tool shares the same JSON contract, `config`, `auth`, `privacy`, and the same `project list`, `team list` and `repository list` discovery commands.

Every tool's package ID is also its command, so `dotnet tool install --global ado-read-pr` installs `ado-read-pr`, and `dnx ado-read-pr show 412` runs it without installing. Commands follow one pattern, `<resource> [<child>] <verb> [<id-or-url>]`, resource first: singular nouns (`pr`, `work-item`, `wiki`, `sprint`, `pipeline`, `project`, `team`, `repository`) with child nouns such as `pr comment`, `pr thread`, `pipeline run` and `pipeline stage`, and the verbs `show` (one item), `list` (many) and `search` (by text).

| Package ID and command | Commands |
| --- | --- |
| `ado-read` | `config`, `auth`, `privacy`, `project list`, `team list`, `repository list`, `pr show <id-or-url>`, `pr list`, `work-item show <id-or-url>`, `work-item list`, `work-item type list`, `wiki list`, `wiki page list\|show\|search`, `sprint list\|show`, `pipeline list`, `pipeline run list --pr <id-or-url>\|--pipeline <name>`, `pipeline run show <id-or-url>`, `pipeline test list --run <id-or-url>`, `pipeline environment list\|show`, `pipeline stage list --approver me` |
| `ado-read-pr` | `show <id-or-url>`, `list [filters]`, `config`, `auth`, `privacy`, `project list`, `team list`, `repository list` |
| `ado-read-work-item` | `show <id-or-url> [--download-images]`, `list [filters \| --wiql]`, `type list`, `config`, `auth`, `privacy`, `project list`, `team list`, `repository list` |
| `ado-read-wiki` | `list`, `page list\|show\|search`, `config`, `auth`, `privacy`, `project list`, `team list`, `repository list` |
| `ado-read-sprint` | `list`, `show`, `config`, `auth`, `privacy`, `project list`, `team list`, `repository list` |
| `ado-read-pipeline` | `list`, `run list --pr <id-or-url>\|--pipeline <name>`, `run show <id-or-url>`, `test list --run <id-or-url>`, `environment list\|show`, `stage list --approver me`, `config`, `auth`, `privacy`, `project list`, `team list`, `repository list` |

The write tools are separate packages, so installing a read tool never gives an agent the ability to post. They share `config`, `auth` and the token with the read tools; they have no `privacy`, `project list`, `team list` or `repository list` commands because they return no Azure DevOps content. By default, every write waits until you approve it in its own approval window (`approval open <id>`); see [Approving writes](writing.md#approving-writes).

| Package ID and command | Commands |
| --- | --- |
| `ado-write` | `config`, `auth`, `approval open <id>`, `batch create\|show\|submit`, `pr create\|update\|merge\|abandon\|reactivate\|requeue\|vote`, `pr comment create\|update`, `pr thread resolve\|unresolve`, `work-item create\|update`, `work-item comment create\|update`, `pipeline run create\|cancel`, `pipeline stage approve\|reject` |
| `ado-write-pr` | `create`, `update <id-or-url>`, `merge <id-or-url>`, `abandon <id-or-url>`, `reactivate <id-or-url>`, `comment create\|update <id-or-url>`, `thread resolve\|unresolve <id-or-url>`, `requeue <id-or-url>`, `vote <id-or-url>`, `approval open <id>`, `batch create\|show\|submit`, `config`, `auth` |
| `ado-write-work-item` | `create`, `update <id-or-url>`, `comment create\|update <id-or-url>`, `approval open <id>`, `batch create\|show\|submit`, `config`, `auth` |
| `ado-write-pipeline` | `run create <pipeline>`, `run cancel <run>`, `stage approve\|reject <run>`, `approval open <id>`, `batch create\|show\|submit`, `config`, `auth` |

In a slice tool the feature name moves into the executable, so `ado-read-wiki page show <url>`, `ado-read-sprint show` and `ado-read-pipeline run list --pr <url>` are the paths there. Commands of another feature are rejected with `invalidArguments`. All examples below use the umbrella `ado-read` paths.

## Requirements

- .NET SDK or runtime 10.0.
- An Azure DevOps personal access token, stored by `auth login` in your operating system's credential vault (see below). Use only the minimum **Work Items (Read)**, **Code (Read)**, **Wiki (Read)**, **Build (Read)**, **Test Management (Read)**, and **Project and Team (Read)** scopes required for the commands you use. Wiki discovery, page lookup, and search need **Wiki (Read)**. **Code (Read)** is needed for pull-request lookups, and additionally for `wiki page show` when it follows a selected search hit to its exact Wiki-backed Git path. The pipeline commands need **Build (Read)**, **Test Management (Read)**, and **Code (Read)** (plus **Project and Team (Read)** for `pipeline run list --pr`). The sprint commands read iterations and team settings, which the **Work Items (Read)** scope covers.
- For the write tools, the same token also needs **Work Items (Read & write)** for creating work items, changing their state and commenting on them, **Code (Read & write)** for pull-request creation, comments, replies, thread status changes, build requeues and votes, **Code (Read)** to link pull requests to a new work item, and **Identity (Read)** when mentioning people, adding reviewers or assigning people by mail address. Every read and write tool uses one token per organization, so log in once with any of them.
- One configured Azure DevOps Services organization at `https://dev.azure.com/{organization}`. Azure DevOps Server is not supported.

## Install

Build the local packages from this repository. Each tool project packs into `artifacts/packages`:

```powershell
dotnet restore AdoRead.slnx --locked-mode
dotnet build AdoRead.slnx --no-restore --configuration Release
dotnet pack src/AdoRead.Cli/AdoRead.Cli.csproj --no-build --configuration Release
dotnet pack src/AdoRead.PullRequests.Cli/AdoRead.PullRequests.Cli.csproj --no-build --configuration Release
dotnet pack src/AdoRead.WorkItems.Cli/AdoRead.WorkItems.Cli.csproj --no-build --configuration Release
dotnet pack src/AdoRead.Wiki.Cli/AdoRead.Wiki.Cli.csproj --no-build --configuration Release
dotnet pack src/AdoRead.Sprints.Cli/AdoRead.Sprints.Cli.csproj --no-build --configuration Release
dotnet pack src/AdoRead.Pipelines.Cli/AdoRead.Pipelines.Cli.csproj --no-build --configuration Release
dotnet pack src/AdoWrite.Cli/AdoWrite.Cli.csproj --no-build --configuration Release
dotnet pack src/AdoWrite.PullRequests.Cli/AdoWrite.PullRequests.Cli.csproj --no-build --configuration Release
dotnet pack src/AdoWrite.WorkItems.Cli/AdoWrite.WorkItems.Cli.csproj --no-build --configuration Release
dotnet pack src/AdoWrite.Pipelines.Cli/AdoWrite.Pipelines.Cli.csproj --no-build --configuration Release
```

Install one package into an isolated local tool path. Replace the name for another tool from the table above:

```powershell
dotnet tool install --tool-path .\.tools\ado-read --add-source .\artifacts\packages ado-read --version 1.0.0
.\.tools\ado-read\ado-read --help
```

From a configured NuGet feed, install the umbrella or any slice globally with its package ID:

```powershell
dotnet tool install --global ado-read
dotnet tool install --global ado-read-pr
dotnet tool install --global ado-read-work-item
dotnet tool install --global ado-read-wiki
dotnet tool install --global ado-read-sprint
dotnet tool install --global ado-read-pipeline
dotnet tool install --global ado-write
dotnet tool install --global ado-write-pr
dotnet tool install --global ado-write-work-item
dotnet tool install --global ado-write-pipeline
```

Updating or uninstalling a tool remains local to the caller, for example:

```powershell
dotnet tool update --global ado-read-pr
dotnet tool uninstall --global ado-read-pr
```

Previews before this naming used the package IDs `AdoRead.Tool`, `AdoRead.PullRequests.Tool`, `AdoRead.WorkItems.Tool`, `AdoRead.Wiki.Tool`, `AdoRead.Sprints.Tool`, `AdoRead.Pipelines.Tool`, `AdoWrite.Tool`, `AdoWrite.PullRequests.Tool` and `AdoWrite.WorkItems.Tool`. Uninstall those first: seven of the nine commands kept their name, and .NET refuses a second package with the same command.

```powershell
dotnet tool uninstall --global AdoRead.Tool
dotnet tool install --global ado-read
```

## Configure authentication and the organization

The token lives only in your operating system's credential vault, and only `auth login` writes it there. The tool never accepts a token as a command-line argument, never reads one from an environment variable or a file, and never writes one to a config file, log, or command output. Keep tokens out of source control and fixtures.

The command examples below assume a global installation or that the tool directory is on `PATH`. For the isolated installation above, replace `ado-read` with `.\.tools\ado-read\ado-read`.

```powershell
ado-read auth login
ado-read auth status
ado-read config show
```

```mermaid
flowchart LR
    A[auth login] -->|masked prompt| V[(OS credential vault)]
    V -->|token held in command memory| R[read commands]
    R -->|read-only requests| D[Azure DevOps]
```

Legend: `auth login` is the only writer of the token. Read commands fetch it from the vault for their configured organization and send it only to that Azure DevOps organization.

By default, the non-secret configuration is stored at `~/.ado-read/config.json`. Pass `--config <path>` to any command to use another file, for example in CI or a test. The first `auth login` writes it; `config set --project <name>` or `--team <name>` changes a default later and keeps the rest (an empty value clears it, and switching projects also clears the team unless you pass `--team`). `config init` writes a file without logging in, for example in CI, and does not overwrite an existing one unless `--force` is supplied.

The configuration holds the organization URL, a whole-command timeout (1–300 seconds, default 30), the bounded project-search concurrency (1–16, default 4), and optional default project and team names (`defaultProject` and `defaultTeam`). It never contains a token.

### Sign in per organization

Create the token in Azure DevOps with only the scopes listed under Requirements, then run `auth login` in an interactive terminal. It prompts `Personal access token for <organization>:` on stderr, masks what you type, checks the token against Azure DevOps, and stores it in your OS vault. Pass `--organization <url>` to store a token for another organization. Every tool has the same commands; in a slice tool they sit on the executable, such as `ado-read-wiki auth login`.

| Command | What it does |
| --- | --- |
| `auth login [--config <path>] [--organization <url>]` | Verifies and stores a token for the organization, sets up the configuration if none exists, and (in read tools) asks for a privacy level if none is set. |
| `auth status [--config <path>] [--organization <url>]` | Reports whether a token is stored for the organization, which vault holds it, and in `actingAs` whose it is. An expired or rejected token fails with `unauthorized` (exit 5) and names the `auth login` command to replace it. |
| `auth logout [--config <path>] [--organization <url>]` | Removes the stored token and reports whether one was removed. |

When you run `auth login`:

- Azure DevOps is asked whose token you typed before anything is stored. If Azure DevOps rejects the token or cannot be reached, `auth login` fails (`unauthorized` or `networkError`, exit 5) and keeps any previously stored token. Redirected input fails with `interactiveTerminalRequired` (exit 2), and a blank token fails with `tokenRequired` (exit 2).
- The output names the vault, confirms storage, puts the token owner's display name in `actingAs`, and adds `replacedStoredToken: true` if it replaced a different stored token. It never includes the token.
- In a read tool, if the organization has no privacy policy yet, `auth login` prompts for one (`1` minimal, `2` standard, `3` full; see [Privacy](privacy.md)).
- When no configuration file exists, `auth login` handles the whole setup. It takes the organization from `--organization` or prompts for it, verifies and stores the token, and then offers a default project (from a numbered list of up to 50 projects, or by name when there are more; leave empty for none) and a default team (if you belong to one team in that project, it picks it without asking; if you belong to several, it prompts). It then writes the configuration file and reports `configurationCreated: true`, `defaultProject` and `defaultTeam`, plus a `notice` showing the `config set` command when no project was set, or when you belong to teams in it and no team was set.
- `auth login` never modifies an existing configuration file. If the file exists and names a different organization than `--organization`, `notice` says so. If the file exists but can't be read, login fails without `--organization`; with `--organization`, it stores the token, leaves the file untouched, and notes why in `notice`. If writing a new file fails, login fails with a message saying the token was stored.

A read or write command with no stored token fails with `missingPat` (exit 5) and names the login command to run.

When Azure DevOps refuses the token (`unauthorized` or `forbidden`, exit 5), the error names the scopes that command needs and the login command that replaces the token. Azure DevOps does not say which scope is missing, so the message lists all the scopes the command uses. A token refused as soon as a command connects, for example because it expired, fails with `unauthorized` in the `authentication` scope, and its message names only the login command, because no scope helps there.

All ten tools share one token per organization and the same configuration file, so `auth login` in any of them signs in all of them, and `auth logout` in any of them signs them all out. `ado-write auth login` (or `ado-write-pr auth login`, `ado-write-work-item auth login`) asks for no privacy level, because the write tools return no Azure DevOps content; until you run `privacy set` in a read tool, read commands fail with `privacyPolicyRequired`.

Earlier prereleases kept the write tools' token separately, under `<organization>#write`. `auth login` and `auth logout` remove that entry when they find it and report `legacyWriteTokenRemoved: true`. After upgrading, run `auth login` once with a token that has both the read and the write scopes you use.

### Credential vaults

| Operating system | Vault | Notes |
| --- | --- | --- |
| Windows | Windows Credential Manager | Stored for the current user on this machine. Not roaming with the domain profile. |
| macOS | Keychain | The current user's login keychain. |
| Linux | Secret Service through libsecret | Needs `libsecret` and a running Secret Service provider in your desktop session, such as gnome-keyring. |

There is no plaintext or file fallback. When no vault is available, for example on Linux without a Secret Service, every command that needs a token fails with `credentialStoreUnavailable` (exit 5). Commands that do not need a token, such as `--help` and `config show`, keep working.

## Commands

```text
ado-read config init --organization https://dev.azure.com/example [--project <name>] [--team <name>] [--config <path>] [--force]
ado-read config show [--config <path>]
ado-read config set [--project <name>] [--team <name>] [--config <path>]
ado-read privacy show [--organization <url>] [--config <path>] [--compact]
ado-read privacy set <minimal|standard|full> [--allow <category>]... [--deny <category>]... [--organization <url>] [--config <path>] [--compact]
ado-read privacy reset [--organization <url>] [--config <path>] [--compact]
ado-read work-item show <id-or-url> [--download-images <empty-directory>] [--config <path>] [--compact]
ado-read work-item list [--project <name>] [--tag <tag>]... [--assignee me|none|<name>] [--state <state>]... [--area <path>]... [--type <type>]... [--top <1..200>] [--full] [--config <path>] [--compact]
ado-read work-item list --wiql <query> [--top <1..200>] [--full] [--config <path>] [--compact]
ado-read work-item type list [--project <name-or-id>] [--full] [--config <path>] [--compact]
ado-read pr show <id-or-url> [--config <path>] [--compact]
ado-read pr list [--author me|<name> | --team <team>|mine | --involving me|<name>] [--reviewer me|<name> [--vote <vote>]] [--mentioned me] [--status active|completed|abandoned|all] [--repository <name-or-id>] [--project <name-or-id>] [--top <1..200>] [--full | --activity] [--config <path>] [--compact]
ado-read pipeline run list --pr <id-or-url> [--project <name>] [--repository <name>] [--log-lines <1..500>] [--config <path>] [--compact]
ado-read pipeline environment list [--project <name>] [--config <path>] [--compact]
ado-read pipeline environment show <id-or-name> [--top <1..200>] [--project <name>] [--config <path>] [--compact]
ado-read pipeline stage list --approver me [--project <name>] [--config <path>] [--compact]
ado-read pipeline run show <id-or-url> [--project <name-or-id>] [--log-lines <1..500>] [--step <name>] [--config <path>] [--compact]
ado-read pipeline test list --run <id-or-url> [--project <name-or-id>] [--outcome failed|all] [--top <1..1000>] [--test-run <id> [--skip <non-negative-int>]] [--config <path>] [--compact]
ado-read project list [--config <path>] [--compact]
ado-read team list [--project <name>] [--all] [--config <path>] [--compact]
ado-read sprint list [--project <name>] [--team <name>] [--timeframe current|past|future] [--config <path>] [--compact]
ado-read sprint show [--project <name>] [--team <name>] [--sprint <name-or-path>] [--state <state>...] [--config <path>] [--compact]
ado-read wiki list [--project <name-or-id>] [--config <path>] [--compact]
ado-read wiki page list [--project <name-or-id>] --wiki <id-or-name> [--version <value>] [--version-type branch|tag|commit] [--top <1..100>] [--continuation-token <opaque>] [--config <path>] [--compact]
ado-read wiki page show [<ado-wiki-url>] [--project <name-or-id>] [--wiki <id-or-name>] [--path </display/page> | --page-id <positive-int> | --git-path </repo/page.md>] [--version <value>] [--version-type branch|tag|commit] [--config <path>] [--compact]
ado-read wiki page search <text> [--project <name-or-id> | --all-projects] [--skip <non-negative-int>] [--top <1..25>] [--config <path>] [--compact]
```

`--compact` removes JSON indentation only. `--help` and `--version` use conventional human-readable command output; every expected command outcome is one JSON document on standard output.

Each resource has its own page with examples and output details: [pull requests](pull-requests.md), [work items](work-items.md), [pipelines](pipelines.md), [sprints](sprints.md), [Wiki](wiki.md), and the [write tools](writing.md). [Privacy](privacy.md) covers privacy levels, [JSON contract and exit codes](json-contract.md) covers output, and [Agent integration](agent-integration.md) covers use from an agent.
