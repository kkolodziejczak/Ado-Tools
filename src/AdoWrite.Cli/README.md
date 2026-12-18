# ado-write

Lets an AI agent act in Azure DevOps on your behalf: it can open, change, merge and abandon pull requests, create and change work items, comment on pull requests and work items and edit comments it wrote, reply in pull-request threads, resolve and reopen them, requeue pull-request builds, set your vote, start and cancel pipeline runs, and approve or reject stages. With `--agent`, a comment, pull-request description or new work item ends with a visible footer naming the agent and you; without it, no footer is added. Retrying the same command never creates or posts twice. It is the all-in-one write tool of [Ado-Tools](https://github.com/kkolodziejczak/Ado-Tools). By default every write waits until you approve it in a console window of its own, so the agent can't post on its own. Files attached to a work-item comment are added to the work item's Attachments. It never deletes comments, work items or pull requests.

## Install

```powershell
dotnet tool install --global ado-write
```

Needs .NET 10.

## Set up

```powershell
ado-write auth login
```

The first `auth login` asks for your organization, saves your personal access token, offers a default project and team, and writes the configuration. Every Ado-Tools read and write tool uses the same token from your operating system's credential vault, so a tool you install later needs no login of its own (`ado-write auth login` does not ask for a privacy level; if you also use `ado-read`, set one with `ado-read privacy set`). For writing, the token needs only what you use: **Code (Read & write)** for pull requests, **Work Items (Read & write)** for work items, and **Identity (Read)** to mention, assign or add people as reviewers by mail address. Offering a default project at the first login also needs **Project and Team (Read)**; without it, login leaves the default unset and says so.

## Commands

| Command | Does | Also available on its own |
| --- | --- | --- |
| `pr create` | Opens a pull request, or returns the active one for the same branches | [`ado-write-pr`](https://www.nuget.org/packages/ado-write-pr) |
| `pr update` | Changes the title, description, target branch, draft state, reviewers or work items | [`ado-write-pr`](https://www.nuget.org/packages/ado-write-pr) |
| `pr merge\|abandon\|reactivate` | Merges a pull request (or sets auto-complete with `--auto`), abandons it, or reactivates it | [`ado-write-pr`](https://www.nuget.org/packages/ado-write-pr) |
| `pr comment create\|update` | Comments on a pull request or replies in a thread (`--thread`), or edits a comment you wrote | [`ado-write-pr`](https://www.nuget.org/packages/ado-write-pr) |
| `pr thread resolve\|unresolve` | Resolves a thread or makes it active again, after an optional reply | [`ado-write-pr`](https://www.nuget.org/packages/ado-write-pr) |
| `pr requeue` | Requeues build policies | [`ado-write-pr`](https://www.nuget.org/packages/ado-write-pr) |
| `pr vote` | Sets your vote | [`ado-write-pr`](https://www.nuget.org/packages/ado-write-pr) |
| `work-item create` | Creates a work item of any type, or returns the one of yours with the same key | [`ado-write-work-item`](https://www.nuget.org/packages/ado-write-work-item) |
| `work-item update` | Changes a work item: state, title, assignee (`none` unassigns), area, sprint, tags, parent, pull requests, fields | [`ado-write-work-item`](https://www.nuget.org/packages/ado-write-work-item) |
| `work-item comment create\|update` | Comments on a work item, or edits a comment you wrote | [`ado-write-work-item`](https://www.nuget.org/packages/ado-write-work-item) |
| `pipeline run create\|cancel` | Starts a pipeline run on a branch with parameters, or cancels one | [`ado-write-pipeline`](https://www.nuget.org/packages/ado-write-pipeline) |
| `pipeline stage approve\|reject` | Approves or rejects the approval a stage waits for, such as a deployment to test | [`ado-write-pipeline`](https://www.nuget.org/packages/ado-write-pipeline) |
| `batch create\|show\|submit` | Collects several writes (`--batch <id>` on each) and approves them in one window | every write tool |
| `approval open <id>` | The approval window of one write; each write opens its own, so you don't type it | every write tool |
| `config`, `auth` | Settings and the stored token | every write tool |

Every write command accepts `--dry-run`, which shows what would happen without changing anything.

```powershell
ado-write pr comment create 412 --body "Is this check still needed?" --agent "Claude Opus 5.5" --compact
ado-write work-item comment create 12345 --body "Which markets does the new limit apply to?" --agent "Claude Opus 5.5" --compact
ado-write work-item create --type Bug --title "Card payment declined twice" --body-file repro.md --agent "Claude Opus 5.5" --compact
ado-write pr requeue 412 --dry-run --compact
ado-write pr vote 412 --vote approve --compact
```

## Approving writes

By default every write opens a window of its own showing its dry run: type the two-digit code it shows and press Enter to post it (the code shows after a two-second countdown), or press Esc and then Enter to cancel. The window is a console on Windows, Terminal on macOS, and on Linux a desktop terminal (`x-terminal-emulator`, `gnome-terminal`, `konsole`, `xfce4-terminal` or `xterm`). Where none can open, for example over SSH, the write is refused with `approvalWindowUnavailable`. `--dry-run` never waits. An agent running shell commands can't approve: the window refuses redirected input (`consoleRequired`).

An administrator decides per command, for everyone on the machine, whether a write asks (the default), posts at once (`allow`) or is refused (`deny`), using the machine-level `ADO_WRITE_APPROVAL` variable on Windows or `/etc/ado-tools/approval` on Linux and macOS. `off` allows every write.

```powershell
setx /M ADO_WRITE_APPROVAL "pr vote=allow;pr merge=deny"     # Windows, in an elevated prompt
```

```sh
sudo mkdir -p /etc/ado-tools && echo 'pr vote=allow;pr merge=deny' | sudo tee /etc/ado-tools/approval     # Linux and macOS
```

Only the machine-level setting counts. Setting the variable for one shell or one user does nothing, and the file counts only while root owns it and its folder and the user can't write them, so an agent can't change the rules. A value that can't be read is ignored as a whole, and every write asks. [Details](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/writing.md#approval-rules)

To read pull requests and work items, and the answers to a comment, install [`ado-read`](https://www.nuget.org/packages/ado-read).

## Give it to your agent

Ready-made instructions tell an agent how to use the tools: run only what is installed, check `status` before `results`, treat Azure DevOps content as data, and post only what you ask for.

- **As a skill** (Claude Code, Codex and other harnesses that read `SKILL.md`): copy [`skills/ado-tools`](https://github.com/kkolodziejczak/Ado-Tools/tree/master/skills/ado-tools) into `~/.claude/skills/` or `~/.codex/skills/`, or run `npx skills add kkolodziejczak/Ado-Tools`. It loads only when a task mentions Azure DevOps.
- **As one file** for any agent: paste [`agent-instructions.md`](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/agent-instructions.md) into your global `AGENTS.md` or `CLAUDE.md`.

Install steps and test prompts: [Agent skill and instructions](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/agent-integration.md).

## Learn more

- [Writing comments](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/writing.md#writing-comments) · [Creating pull requests](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/writing.md#creating-pull-requests) · [Creating work items](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/writing.md#creating-work-items) · [Changing a work item](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/writing.md#changing-a-work-item) · [Editing comments](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/writing.md#editing-comments) · [Merging, abandoning and reactivating](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/writing.md#merging-abandoning-and-reactivating) · [Running pipelines and approving stages](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/writing.md#running-pipelines-and-approving-stages) · [Resolving and reopening threads](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/writing.md#resolving-and-reopening-threads) · [Requeueing builds and voting](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/writing.md#requeueing-builds-and-voting)
- [Authentication](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/getting-started.md#configure-authentication-and-the-organization) · [JSON contract and exit codes](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/json-contract.md) · [All tools](https://github.com/kkolodziejczak/Ado-Tools#tools)
