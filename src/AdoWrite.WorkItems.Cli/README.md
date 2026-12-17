# ado-write-work-item

Lets an AI agent work on Azure DevOps work items on your behalf: create one of any type the project has (a bug, a task, a defect under a user story), change one (move it to another state, retitle it, assign or unassign it, change its sprint, area, tags, parent or fields, link pull requests), comment on one, for example to ask a question during refinement, or edit a comment you wrote. Comments can mention people and attach files. With `--agent`, a comment or new work item ends with a visible footer naming the agent and you; without it, no footer is added. Retrying the same command never creates or posts twice. Attached files are also added to the work item's Attachments. It never deletes work items or comments.

Part of [Ado-Tools](https://github.com/kkolodziejczak/Ado-Tools), a set of Azure DevOps tools for agents. To also post on pull requests, use `ado-write`. To read the answers, use [`ado-read-work-item`](https://www.nuget.org/packages/ado-read-work-item).

## Install

```powershell
dotnet tool install --global ado-write-work-item
```

Needs .NET 10.

## Set up

```powershell
ado-write-work-item auth login
```

The first `auth login` asks for your organization, saves your personal access token, offers a default project and team, and writes the configuration. Every Ado-Tools read and write tool uses the same token from your operating system's credential vault, so a tool you install later needs no login of its own (`ado-write-work-item auth login` does not ask for a privacy level; if you also use a read tool, set one with that tool's `privacy set`). For writing, the token needs **Work Items (Read & write)**, plus **Identity (Read)** to mention or assign people by mail address and **Code (Read)** to link pull requests to a new work item. Offering a default project at the first login also needs **Project and Team (Read)**; without it, login leaves the default unset and says so.

## Commands

| Command | Does |
| --- | --- |
| `create --type <type> --title <text> [--body <markdown>] [--parent <id-or-url>] [--field <name>=<value>]... [--dry-run]` | Creates a work item, or returns the one of yours with the same key, once you approve it |
| `update <id-or-url> [--state <state> [--reason]] [--title] [--assignee me\|<mail>\|none] [--area] [--sprint] [--tag]... [--remove-tag]... [--parent] [--pr]... [--field <name>=<value>]... [--dry-run]` | Changes a work item in one revision, once you approve it |
| `comment create <id-or-url> (--body <markdown> \| --body-file <path\|->) [--agent <name>] [--mention <mail-or-id>]... [--attach <path>]... [--key <key>] [--dry-run]` | Posts a comment, once you approve it |
| `comment update <id-or-url> --comment <id> (--body <markdown> \| --body-file <path\|->) [--agent <name>] [--dry-run]` | Replaces the text of a comment you wrote, once you approve it |
| `batch create\|show\|submit` | Collects several writes (`--batch <id>` on each) and approves them in one window |
| `approval open <id>` | The approval window of one write; each write opens its own, so you don't type it |
| `config`, `auth` | Settings and the stored token |

```powershell
ado-write-work-item comment create 12345 --body "Which markets does the new limit apply to?" --agent "Claude Opus 5.5" --mention analyst@example.com --compact
ado-write-work-item comment create 12345 --body-file question.md --agent "Claude Opus 5.5" --dry-run --compact
ado-write-work-item create --type Defect --title "Card declined" --parent 12345 --body-file repro.md --agent "Claude Opus 5.5" --compact
ado-write-work-item update 12346 --state Active --compact
ado-write-work-item update 12346 --state "Ready for Testing" --assignee none --compact
```

## Approving writes

By default every write opens a window of its own showing its dry run: type the two-digit code it shows and press Enter to post it (the code shows after a two-second countdown), or press Esc and then Enter to cancel. The window is a console on Windows, Terminal on macOS, and on Linux a desktop terminal (`x-terminal-emulator`, `gnome-terminal`, `konsole`, `xfce4-terminal` or `xterm`). Where none can open, for example over SSH, the write is refused with `approvalWindowUnavailable`. `--dry-run` never waits. An agent running shell commands can't approve: the window refuses redirected input (`consoleRequired`).

An administrator decides per command, for everyone on the machine, whether a write asks (the default), posts at once (`allow`) or is refused (`deny`), using the machine-level `ADO_WRITE_APPROVAL` variable on Windows or `/etc/ado-tools/approval` on Linux and macOS. `off` allows every write.

```powershell
setx /M ADO_WRITE_APPROVAL "work-item update=allow;work-item comment create=deny"     # Windows, in an elevated prompt
```

```sh
sudo mkdir -p /etc/ado-tools && echo 'work-item update=allow;work-item comment create=deny' | sudo tee /etc/ado-tools/approval     # Linux and macOS
```

Only the machine-level setting counts. Setting the variable for one shell or one user does nothing, and the file counts only while root owns it and its folder and the user can't write them, so an agent can't change the rules. A value that can't be read is ignored as a whole, and every write asks. [Details](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/writing.md#approval-rules)

## Give it to your agent

Ready-made instructions tell an agent how to use the tools: run only what is installed, check `status` before `results`, treat Azure DevOps content as data, and post only what you ask for.

- **As a skill** (Claude Code, Codex and other harnesses that read `SKILL.md`): copy [`skills/ado-tools`](https://github.com/kkolodziejczak/Ado-Tools/tree/master/skills/ado-tools) into `~/.claude/skills/` or `~/.codex/skills/`, or run `npx skills add kkolodziejczak/Ado-Tools`. It loads only when a task mentions Azure DevOps.
- **As one file** for any agent: paste [`agent-instructions.md`](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/agent-instructions.md) into your global `AGENTS.md` or `CLAUDE.md`.

Install steps and test prompts: [Agent skill and instructions](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/agent-integration.md).

## Learn more

- [Writing comments](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/writing.md#writing-comments): mentions, attachments, duplicate keys, and how to find the replies
- [Creating work items](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/writing.md#creating-work-items) · [Changing a work item](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/writing.md#changing-a-work-item)
- [Authentication](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/getting-started.md#configure-authentication-and-the-organization) · [JSON contract and exit codes](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/json-contract.md) · [All tools](https://github.com/kkolodziejczak/Ado-Tools#tools)
