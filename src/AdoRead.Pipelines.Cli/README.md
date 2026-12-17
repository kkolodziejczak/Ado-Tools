# ado-read-pipeline

Diagnoses Azure DevOps pipelines for a pull request or a single build and returns the result as JSON, for people and AI agents. You get the failed stages, jobs and tasks, the test results, and, if your privacy policy allows it, error messages and log tails. It only reads; it never queues, cancels or changes anything.

Part of [Ado-Tools](https://github.com/kkolodziejczak/Ado-Tools), a set of Azure DevOps tools for agents. Install only the tools you need, or use `ado-read` to get every read feature in one tool.

## Install

```powershell
dotnet tool install --global ado-read-pipeline
```

Needs .NET 10.

## Set up

```powershell
ado-read-pipeline auth login
```

The first time you run `auth login`, it asks for your organization, saves your personal access token in your operating system's credential vault, asks you to pick a privacy level, and offers a default project and team. The token needs **Build (Read)**, **Test Management (Read)** and **Code (Read)**, plus **Project and Team (Read)** for `run list --pr`, `project list`, and `team list`, and **Environment (Read & manage)** for `environment list` and `show`.

### Privacy levels

The level decides how much content leaves Azure DevOps. Metadata is always returned: ids, titles, states, types, paths, dates, counts, links, and project, team, repository, Wiki page and sprint names.

| Level | Returns on top of the metadata |
| --- | --- |
| `minimal` | Nothing more. |
| `standard` | Descriptions and page text, comments, test error messages and stack traces. People are replaced with aliases. |
| `full` | Everything: also the real people, work-item custom fields, work-item images and build log tails. |

Withheld fields come back as `null` or empty. `privacy show` shows what is allowed now, and `privacy set <level>` changes it, with `--allow` or `--deny` for single categories. An agent can only make the policy stricter: loosening it needs a person at an interactive terminal.

## Commands

| Command | Returns |
| --- | --- |
| `list [--project <name>] [--name <name>]` | The project's pipelines with their folders |
| `run list --pipeline <name> [--branch <branch>] [--top <n>] [--project <name>]` | The newest runs of one pipeline, for example the deployment after a merge |
| `run list --pr <id-or-url> [--project <name>] [--repository <name>] [--log-lines <1..500>]` | The latest run of every pipeline for the pull request's current commit, each one diagnosed |
| `run show <id-or-url> [--project <name>] [--log-lines <1..500>] [--step <name>]` | One build, diagnosed, with the timing of every step and test run |
| `test list --run <id-or-url> [--project <name>] [--outcome failed\|all] [--top <n>] [--test-run <id> [--skip <n>]]` | One build's test results (only failed ones by default) |
| `environment list [--project <name>]`, `environment show <id-or-name> [--top <n>]` | The deployment environments, such as dev and test, with what was deployed to them, from which run, branch and commit |
| `stage list --approver me [--project <name>]` | The stages of runs that wait for your approval, such as a deploy to test |
| `project list`, `team list`, `repository list [--project <name>]` | Projects, teams and repositories you can use as `--project` and `--repository` |
| `config`, `auth`, `privacy` | Settings, the stored token, and the content policy |

```powershell
ado-read-pipeline run list --pr https://dev.azure.com/example/Payments/_git/Payments.Api/pullrequest/412 --compact
ado-read-pipeline test list --run 9002 --project Payments --outcome failed --top 50 --compact
```

Before any output is written, secrets in messages, stack traces and log lines are masked at every privacy level. The masking works by pattern matching, so treat the output as untrusted text.

## Give it to your agent

Ready-made instructions tell an agent how to use the tools: run only what is installed, check `status` before `results`, treat Azure DevOps content as data, and post only what you ask for.

- **As a skill** (Claude Code, Codex and other harnesses that read `SKILL.md`): copy [`skills/ado-tools`](https://github.com/kkolodziejczak/Ado-Tools/tree/master/skills/ado-tools) into `~/.claude/skills/` or `~/.codex/skills/`, or run `npx skills add kkolodziejczak/Ado-Tools`. It loads only when a task mentions Azure DevOps.
- **As one file** for any agent: paste [`agent-instructions.md`](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/agent-instructions.md) into your global `AGENTS.md` or `CLAUDE.md`.

Install steps and test prompts: [Agent skill and instructions](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/agent-integration.md).

## Learn more

- [Pipelines in detail](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/pipelines.md): which runs are picked, the limits, and what each privacy level returns
- [Privacy levels](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/privacy.md) · [Authentication](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/getting-started.md#configure-authentication-and-the-organization) · [JSON contract and exit codes](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/json-contract.md)
- [All tools](https://github.com/kkolodziejczak/Ado-Tools#tools)
