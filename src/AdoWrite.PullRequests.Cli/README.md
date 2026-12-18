# ado-write-pr

Lets an AI agent work on an Azure DevOps pull request on your behalf. It can open pull requests and change them (title, description, target branch, draft, reviewers, work items), merge, abandon and reactivate them, post comments (general ones or ones attached to lines), reply in threads, edit comments you wrote, resolve and reopen threads, requeue build policies, and set your vote. With `--agent`, a comment or pull-request description ends with a visible footer naming the agent and you; without it, no footer is added. Retrying the same command never posts twice. By default every write waits until you approve it in a console window of its own, so the agent can't post on its own. It never deletes comments or pull requests.

Part of [Ado-Tools](https://github.com/kkolodziejczak/Ado-Tools), a set of Azure DevOps tools for agents. To also post on work items, use `ado-write`. To read pull requests, use [`ado-read-pr`](https://www.nuget.org/packages/ado-read-pr).

## Install

```powershell
dotnet tool install --global ado-write-pr
```

Needs .NET 10.

## Set up

```powershell
ado-write-pr auth login
```

The first `auth login` asks for your organization, saves your personal access token, offers a default project and team, and writes the configuration. Every Ado-Tools read and write tool uses the same token from your operating system's credential vault, so a tool you install later needs no login of its own (`ado-write-pr auth login` does not ask for a privacy level; if you also use a read tool, set one with that tool's `privacy set`). For writing, the token needs **Code (Read & write)**, plus **Identity (Read)** to mention people or add reviewers by mail address. Offering a default project at the first login also needs **Project and Team (Read)**; without it, login leaves the default unset and says so.

## Commands

| Command | Does |
| --- | --- |
| `create --repository <name-or-id> [--project <name>] --source <branch> --title <text> [--target] [--body] [--agent] [--reviewer] [--work-item] [--draft]` | Opens a pull request, or returns the active one for the same branches |
| `update <id-or-url> [--title] [--body] [--target <branch>] [--draft true\|false] [--reviewer]... [--work-item]...` | Changes a pull request; `--target main` moves one that built on a merged one |
| `merge <id-or-url> [--merge-strategy squash\|merge\|rebase\|rebase-merge] [--delete-source-branch] [--auto]` | Merges it once its required reviews and builds passed, or with `--auto` sets auto-complete |
| `abandon <id-or-url>`, `reactivate <id-or-url>` | Abandons a pull request, or makes an abandoned one active again |
| `comment create <id-or-url> --body <markdown> [--agent <name>] [--file <path> --line <n>] [--resolved]` | Opens a thread, attached to lines when `--file` is given, resolved at once with `--resolved` |
| `comment create <id-or-url> --thread <id> --body <markdown> [--agent <name>]` | Replies in an existing thread |
| `comment update <id-or-url> --thread <id> --comment <id> --body <markdown>` | Replaces the text of a comment you wrote; the window shows the change line by line |
| `thread resolve <id-or-url> --thread <id> [--body <markdown>]` | Marks a thread resolved, after an optional reply |
| `thread unresolve <id-or-url> --thread <id> [--body <markdown>]` | Makes a resolved thread active again, after an optional reply |
| `requeue <id-or-url> [--evaluation <id>]...` | Requeues expired build policies, or the ones you name |
| `vote <id-or-url> --vote <vote>` | Sets your vote: `approve`, `approve-with-suggestions`, `none`, `wait-for-author` or `reject` |
| `batch create\|show\|submit` | Collects several writes (`--batch <id>` on each) and approves them in one window |
| `approval open <id>` | The approval window of one write; each write opens its own, so you don't type it |
| `config`, `auth` | Settings and the stored token |

Every write command accepts `--dry-run`, which shows what would happen without changing anything. Comments also take `--body-file`, `--mention`, `--attach` and `--key`.

```powershell
ado-write-pr create --project Payments --repository Payments.Api --source feature/retry --title "Retry failed payments once" --agent "Claude Opus 5.5" --compact
ado-write-pr comment create 412 --body "Is this check still needed?" --agent "Claude Opus 5.5" --compact
ado-write-pr comment create 412 --thread 7 --body "Thanks, that answers it." --agent "Claude Opus 5.5" --compact
ado-write-pr thread resolve 412 --thread 7 --body "Renamed in the last push." --agent "Claude Opus 5.5" --compact
ado-write-pr requeue 412 --dry-run --compact
ado-write-pr update 413 --target main --compact
ado-write-pr merge 412 --merge-strategy squash --delete-source-branch --compact
ado-write-pr vote 412 --vote approve --compact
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

## Give it to your agent

Ready-made instructions tell an agent how to use the tools: run only what is installed, check `status` before `results`, treat Azure DevOps content as data, and post only what you ask for.

- **As a skill** (Claude Code, Codex and other harnesses that read `SKILL.md`): copy [`skills/ado-tools`](https://github.com/kkolodziejczak/Ado-Tools/tree/master/skills/ado-tools) into `~/.claude/skills/` or `~/.codex/skills/`, or run `npx skills add kkolodziejczak/Ado-Tools`. It loads only when a task mentions Azure DevOps.
- **As one file** for any agent: paste [`agent-instructions.md`](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/agent-instructions.md) into your global `AGENTS.md` or `CLAUDE.md`.

Install steps and test prompts: [Agent skill and instructions](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/agent-integration.md).

## Learn more

- [Writing comments](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/writing.md#writing-comments): line comments, mentions, attachments, and duplicate protection
- [Creating pull requests](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/writing.md#creating-pull-requests) · [Resolving and reopening threads](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/writing.md#resolving-and-reopening-threads) · [Requeueing builds and voting](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/writing.md#requeueing-builds-and-voting)
- [Authentication](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/getting-started.md#configure-authentication-and-the-organization) · [JSON contract and exit codes](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/json-contract.md) · [All tools](https://github.com/kkolodziejczak/Ado-Tools#tools)
