# Write tools

## Approving writes

By default every write waits for your approval. An agent's `ado-write` command doesn't post on its own: it saves the write, opens a terminal window for it, and returns. You read what will be sent, then type the two-digit code the window shows and press Enter to post it, or press Esc and then Enter to cancel.

```mermaid
flowchart TD
    A["Agent: ado-write pr comment create ..."] --> B["A new window opens<br/>with this write"]
    B --> C["Agent gets pendingApproval<br/>and carries on"]
    B --> D["The window shows the dry run"]
    D --> E{"You"}
    E -->|"code + Enter"| F["Dry run again: unchanged?"]
    F -->|"yes"| G["Posted with your token"]
    F -->|"no"| D
    E -->|"Esc, then Enter"| H["Cancelled, nothing posted"]
```

```text
ado-write approval open <id>
```

Each write opens a window of its own: a console on Windows, Terminal on macOS, and on a Linux desktop the first terminal found of `x-terminal-emulator`, `gnome-terminal`, `konsole`, `xfce4-terminal` and `xterm`. On Windows the window opens only in a desktop session a person sees, not from a service or a scheduled task; on macOS and Linux the terminal programs are started from system folders, never from `PATH`.

The window shows the organization, who it posts as, the agent that asked (`--agent`), and the write as a dry run sees it: the title of the pull request or work item it acts on, the thread a reply or status change acts on (where it is attached, its first and last comment cut to 100 characters, and how many are between), comment text with its footer, line range, people mentioned by name, attachments with their SHA-256 prefix, the vote, the thread status, each build with its evaluation ID, build ID and status, a new pull request's repository, branches, reviewers, work items and draft flag, a new work item's type, title, project, area, sprint, state, assignee, tags, parent, pull requests, fields and the field its body goes to, a merge's branches, strategy and every reviewer's vote, a pipeline run's pipeline, branch and parameters, and a stage approval's approvers and instructions. Every value a write changes, such as a state, an assignee, a vote, a thread status or a target branch, shows the value now in red and the new one in green. An edited comment or description shows line by line: its size first, removed lines in red with `-`, added lines in green with `+`, two unchanged lines around each change, and longer unchanged stretches folded into `… 24 unchanged lines …`. The line next to the keys repeats the target (for a new pull request its repository and branches, for an edit how many lines it changes) so long text can't scroll them out of sight. Any control, format or invisible character in text the agent chose is drawn as a code such as `^[`, `<U+202E>` or `<U+FE0F>`, so it can't disguise itself.

The code shows only after the dry run succeeds and a two-second countdown finishes. It is a new random number from 10 to 99 for every write and every changed preview, drawn in large cyan digits, and it appears only in the window, never in what the agent gets back. Keys typed before it appears are dropped, so nothing typed for another window counts, not even the right code. Typing the code and pressing Enter posts; a wrong code clears the entry and cancels nothing; Backspace corrects a digit; Esc and then Enter cancels; any other key does nothing, so no single stray key decides a write. Before posting, the window runs the dry run again. If anything changed since you read it (for example, someone resolved the thread), it shows the updated preview with a new code and starts the countdown again. When the dry run plans no change (the pull request, work item or comment already exists, the status, state or vote is already set, or no build needs a requeue), the window says so and posting sends nothing.

The post keeps what the dry run resolved: a new pull request's target branch, the builds a requeue showed, the resolved people for mentions or reviewers, the comment's or new work item's duplicate key, the checked configuration, and the token. It sends nothing if the token was replaced or removed meanwhile, for example by `auth login` or `auth logout` (`tokenChanged`), if an attached file's bytes changed since you read them (`attachmentChanged`) a line comment's pull request received a new iteration (`iterationChanged`), a work item that changes was edited since you read it (`workItemChanged`), or a pull request to merge got new commits since you read it (`pullRequestChanged`). Afterwards it shows the outcome (such as `created`, `updated`, `merged`, `voted`, `changed`, `requeued`, `queued`, `approved`, or `duplicate`, plus the reply's outcome after a resolve) with the link, or explains why it wasn't posted. Closing the window deletes the pending write so it is never offered twice. A write no window claims within five minutes is never shown, and one left behind by a killed window or command is deleted a day later; a window that stays open keeps its write.

Where no window can open (for example over SSH or on Linux without a desktop), the write fails with `approvalWindowUnavailable` and nothing is kept. If the command is stopped while waiting for the window, the write is withdrawn and the command returns `cancelled`. `approval open <id>` is what the window runs; you don't need to type it. The window of `ado-write-pr` posts only pull-request writes, that of `ado-write-work-item` only work-item writes, and that of `ado-write-pipeline` only pipeline writes (`writeNotInThisTool`). The window reads keys only from an interactive console: if its input or output is redirected, as happens for an agent's shell commands, it refuses with `consoleRequired`.

Before opening the window, the command freezes the write under `~/.ado-read/approvals` with the text of `--body` or `--body-file`, copies of any `--attach` files, and the organization it was checked against, so editing those files or the configuration afterwards doesn't change what gets posted. A saved write that names a file outside its folder (such as `--body-file`) is never shown. If the configuration now points to another organization, the window stops with `organizationChanged`. Without a home folder to save the write in, the command fails with `approvalSaveFailed`.

`--dry-run` never waits for approval and returns the preview right away. A real write returns `status: "pendingApproval"` with exit code `0` once its window is open, with `outcome: "pendingApproval"`, `approvalId` and `message` in `results[0]`. That doesn't tell the agent whether you posted or cancelled it; check later with `ado-read` (for example `ado-read pr show <id>`). An administrator can also let specific commands post right away or block them completely; see [Approval rules](#approval-rules).

Approval stops an agent that uses `ado-write` as intended, or skips `--dry-run`, from posting behind your back. It doesn't stop a program running as you that sets out to bypass it, such as one that runs the window in a pseudo-terminal, injects keystrokes, clicks it through computer use, or reads the token from your credential vault and calls Azure DevOps directly.

### Approving several writes in one window

An agent that posts several writes, for example comments on different pull requests, can collect them in a batch, so you approve them in one window instead of one window each.

```text
ado-write batch create [--compact]
ado-write <any write command> ... --batch <batchId>
ado-write batch show <batchId> [--compact]
ado-write batch submit <batchId> [--compact]
```

```mermaid
flowchart TD
    A["batch create"] -->|"batchId"| B["pr comment create ... --batch batchId"]
    B -->|"its dry run, or its error"| C["more writes with --batch"]
    C --> D["batch submit"]
    D --> E["One window: each write in turn"]
    E -->|"code + Enter"| F["Posted"]
    E -->|"Esc, then Enter"| G["Skipped"]
    F --> H["batch show: what happened to each"]
    G --> H
```

`batch create` returns a new `batchId`, a random GUID. Every write command takes `--batch <batchId>`: instead of opening a window, it checks the command, freezes the write into the batch the same way a single write is frozen for its window, and runs its dry run from that copy. Only a write whose dry run succeeds joins the batch: it returns `outcome: "batched"`, the write's `item` number in the batch (it never changes), and `preview`, the dry run's `results`. A write whose dry run fails is not added, and the agent gets the dry run's error, such as `threadNotFound`. `--batch` with `--dry-run` is refused with `conflictingOptions`, a command the administrator denies with `writeDenied`, and an unknown or expired batch with `batchNotFound`.

`batch submit` opens one window and returns `status: "pendingApproval"` with the number of `writes`. The window lists every write with its state and shows one at a time, exactly like a single write: its dry run, a new code, and the check before posting. Type the code and press Enter to post it, or press Esc and then Enter to skip it and go to the next. At the end the window shows what happened to each write.

A batch is used once. A submitted batch takes no more writes and can't be submitted again (`batchSubmitted`), an empty one can't be submitted (`batchEmpty`), and one that no window takes within five minutes, for example because none can open (`approvalWindowUnavailable`), is withdrawn for good. The window keeps what happened to each write as it goes, so even a window that is killed leaves that behind. When it closes, the frozen writes are deleted and only what happened to each is kept. `batch show` returns the batch's `state` (`open`, `submitted`, `inWindow`, `withdrawn`, `done`, or `closed` when its window ended before it finished, for example because it was killed), `createdAtUtc`, `expiresAtUtc` and its `items`, each with `item`, `write`, `state` (`waiting`, `posted`, `unchanged`, `skipped`, `failed`, `notPosted`, `notShown`, or `uncertain` when the window ended while it was being sent, so check Azure DevOps) and `detail` (the outcome and link, or why it wasn't posted). A batch, open or done, is deleted a day after it was created; then it is `batchNotFound`. Batches are kept under `~/.ado-read/batches`, readable only by you.

Each write still follows the [approval rules](#approval-rules) when it is posted, so a command denied after it was added is refused in the window.

### Approval rules

An administrator can set per-command rules for everyone on the machine to decide what each non-dry-run write does:

| Rule | What happens |
|---|---|
| `ask` | Opens the approval window (the default) |
| `allow` | Posts right away without opening a window |
| `deny` | Refused with `writeDenied` (exit 5); `--dry-run` still works |

Write rules as `<command>=<allow|ask|deny>` entries separated by `;` or new lines. `default=<rule>` covers any command not listed and defaults to `ask`; `off` on its own means `default=allow`, and `on` on its own means `default=ask`. The command names are `pr create`, `pr update`, `pr merge`, `pr abandon`, `pr reactivate`, `pr comment create` (a new thread or a reply), `pr comment update`, `pr thread resolve`, `pr thread unresolve`, `pr requeue`, `pr vote`, `work-item create`, `work-item update`, `work-item comment create`, `work-item comment update`, `pipeline run create`, `pipeline run cancel`, `pipeline stage approve` and `pipeline stage reject`. A name from before the commands were named resource first, such as `pr comment`, `pr reply` or `pr resolve`, is not read: the whole value is ignored, every write asks, and the message names the new command.

```powershell
# Windows, in an elevated prompt
setx /M ADO_WRITE_APPROVAL "pr vote=allow;pr requeue=allow;work-item comment create=deny"
```

```sh
# Linux and macOS
sudo mkdir -p /etc/ado-tools
printf 'pr vote=allow\npr requeue=allow\nwork-item comment create=deny\n' | sudo tee /etc/ado-tools/approval
```

Only an administrator can change the rules, so an unprivileged agent can't weaken them. On Windows the tools read `ADO_WRITE_APPROVAL` from the machine scope only, which requires an elevated prompt; process or user environment variables are ignored. On Linux and macOS `/etc/ado-tools/approval` counts only while `root` owns both the file and `/etc/ado-tools` and the user running the tool can't write either. An agent running as an administrator or as `root` can change them.

If any entry can't be parsed (an unknown command, a rule other than `allow`, `ask` or `deny`, or a command or `default` set twice), the whole value is ignored and every write falls back to `ask`. When that happens, a `pendingApproval` envelope carries an `approvalRulesIgnored` entry in `errors` explaining why, and a refused write appends the same explanation to its error message.

When `pr thread resolve` or `pr thread unresolve` includes `--body` or `--body-file`, it also posts a reply, so it follows the stricter of its own rule and the `pr comment create` rule. Likewise `pr comment create --resolved` also resolves its thread, so it follows the stricter of the `pr comment create` and `pr thread resolve` rules, and `pr update --work-item` changes work items, so it follows the stricter of the `pr update` and `work-item update` rules. Rules take effect on the next command, and an approval window re-reads them before every preview and post, so a command denied after a write was saved (or while its window is open) is refused with `writeDenied`.

## Writing comments

```text
ado-write pr comment create <id-or-url> (--body <markdown> | --body-file <path|->) [--agent <name>] [--file <path> --line <n> [--end-line <n>] [--side right|left]] [--resolved] [--mention <mail-or-id>]... [--attach <path>]... [--key <key>] [--dry-run] [--config <path>] [--compact]
ado-write pr comment create <id-or-url> --thread <id> (--body <markdown> | --body-file <path|->) [--agent <name>] [--mention <mail-or-id>]... [--attach <path>]... [--key <key>] [--dry-run] [--config <path>] [--compact]
ado-write work-item comment create <id-or-url> (--body <markdown> | --body-file <path|->) [--agent <name>] [--mention <mail-or-id>]... [--attach <path>]... [--key <key>] [--dry-run] [--config <path>] [--compact]
```

```powershell
ado-write work-item comment create 12345 --body "Which markets does the new limit apply to?" --agent "Claude Opus 5.5" --mention analyst@example.com --compact
ado-write pr comment create 412 --body "Is this check still needed?" --agent "Claude Opus 5.5" --compact
ado-write pr comment create 412 --file /src/Payments/Retry.cs --line 40 --end-line 44 --body-file question.md --agent "Claude Opus 5.5" --compact
ado-write pr comment create 412 --body-file how-to-test.md --resolved --agent "Claude Opus 5.5" --compact
ado-write pr comment create 412 --thread 7 --body "Thanks, that answers it." --agent "Claude Opus 5.5" --compact
```

`pr comment create` without `--file` opens a general thread. With `--file` and `--line`, it attaches the thread to those lines of the latest iteration, compared with the common commit the way the pull request's "all changes" view shows it. `--side right` (default) comments on the new file and `--side left` on the old one. The file must be changed by the pull request and the lines must exist on that side, or the command fails with `fileNotInPullRequest`, `lineOutOfRange` or `lineSideUnavailable` and posts nothing. `pr comment create --resolved` resolves the new thread (`fixed`) right after creating it, for a note that needs no answer, such as how to test the change; it is one write in one approval window, sent as two requests. If the thread is created but its status can't be set, the result is `partial` (exit `4`) and running the same command again finds the comment by its key and only resolves its thread. `pr comment create --thread <id>` replies in an existing thread, answering its first comment, so a conversation stays together; get thread IDs from `ado-read pr show`. A reply takes no `--file`, `--line`, `--end-line`, `--side` or `--resolved` (`conflictingOptions`): it goes where its thread already is, and `pr thread resolve --body` replies and resolves. Work-item comments are not threaded, so a conversation continues with further `work-item comment create` calls.

The body is Markdown, and work-item comments are posted in Markdown format too so both render the same. `--body-file` reads a UTF-8 file, or standard input for `-`, of up to 1,048,576 characters, here and on every other command that takes it; a longer one is refused with `bodyFileTooLarge` and an unreadable one with `bodyFileUnreadable`. Without `--agent`, no footer is added. With `--agent`, the comment ends with a visible footer, `🤖 *Posted by <agent> on behalf of <you>*`, where `<agent>` is the `--agent` value (for example `Claude Opus 5.5`) and `<you>` is the token owner's display name. Agents posting for you should pass `--agent`.

Each `--mention` takes a mail address or an identity ID; prefer mail addresses, because display names often match more than one person. A mail address must match one active person (`mentionNotFound` or `mentionAmbiguous` otherwise). Mentions go at the start of the comment and notify the people named.

The last line of every comment is a hidden marker, `<!-- ado-write:<key> -->`. Before posting, the command looks for a comment of yours carrying the same key on the same target and returns it with `outcome: "duplicate"` instead of posting again. Without `--key`, the key is a hash of the target, the lines or thread, the mentions, any attached files and the body, so retrying an identical command is safe. Pass `--key` (1 to 64 letters, digits, dots, colons, dashes and underscores, such as `refine-it:123:r2`) to ask the same question twice on purpose, namespace posts, or make a retry with edited wording count as the same comment. The key leaves out `--agent`, so a retry that only adds, drops or changes `--agent` still returns the earlier comment with a `notice` saying the footer differs; pass a new `--key` to post again with the new footer.

A key names one comment per pull request or work item, and only your own comments count, so someone quoting the marker never stands in for a post. The duplicate check runs before line anchors are resolved again, so a retry still finds a line comment after a later push moved those lines. After posting, `markerKept: false` means Azure DevOps dropped the marker, so a later retry won't detect it. Two runs with the same key on one machine take turns so concurrent identical commands post once. Each request is sent once: if Azure DevOps fails with `serviceUnavailable`, `networkError` or `timeout`, the comment may still have landed, so run the same command again and the key will find it. `<` and `>` in attached file names are escaped as `&lt;` and `&gt;` in the Markdown link label so a file name can't plant a marker.

Each `--attach` uploads one file (up to 10 per comment, 25 MB each, distinct file names) and links it after the body: images (`png`, `jpg`, `jpeg`, `gif`, `webp`, `bmp`) are embedded inline as `![name](url)`, and other files are linked as `📎 [name](url)`. On a pull request the file is stored under `<first 12 hex of its SHA-256>-<name>`. On a work item each file is also added to Attachments right after upload, with the attachment comment `ado-write:<key> sha256:<hash>`, before the comment is posted. A file already uploaded with the same name and content is reused (`reused: true`), so retrying an interrupted run doesn't upload or attach anything twice. Every file is read and hashed before anything is sent, mentions are resolved before any upload, and bytes are re-verified against that hash during upload (`attachmentChanged` if modified in between). An interrupted work-item run leaves at most one uploaded file not yet attached, and a retry uploads that one again.

`--dry-run` resolves the target, lines, mentions and duplicate check and returns the exact `text` that would be posted, with `outcome: "preview"`, without posting or uploading. File links in a preview use `attachment:<name>` because real URLs exist only after upload.

A result has `outcome` (`created`, `duplicate` or `preview`), `target` (`pullRequest` or `workItem`), `targetId`, `targetTitle`, `threadId`, `commentId`, the browser `url`, the `anchor` of a line comment (`filePath`, `side`, `startLine`, `endLine`, `iterationId`), the resolved `mentions` (`input`, `id` and, when Azure DevOps gives it, `displayName`), the `attachments` (`name`, `length`, `sha256`, `url`, `reused`), the `key`, and `actingAs`, the display name of the token owner the comment is posted as. A reply has `thread`, the thread it answers (see [Resolving and reopening threads](#resolving-and-reopening-threads)). With `--resolved`, `threadStatus` is the thread's status after the command and `previousThreadStatus` its status before (`active` for a new thread; a preview of a new thread has none). It never echoes comment or work-item text beyond `thread`'s excerpts; only a preview carries `text`. A missing pull request, thread or work item returns `status: "notFound"` with exit code `3`.

A refinement or review session that waits for answers combines the read and write tools:

```mermaid
flowchart TD
    A[Agent drafts a question] --> B[ado-write ... comment create]
    B --> C[Person answers in Azure DevOps]
    C --> D[ado-read pr show / work-item show]
    D --> E[Agent reads comments after its own]
    E --> F[Session continues]
    F --> G[ado-write pr comment create / work-item comment create]
```

For a work item, find replies to the latest round using the read output (needs a privacy level that allows `comments`, plus `people` for real author names instead of aliases):

1. Run `ado-read work-item show <id> --compact`. Its `comments` are ordered by `id`, which grows with each new comment.
2. Take the last comment whose `rawText` contains `<!-- ado-write:refine-it:<id>:` as the latest round. Its key says which round it was.
3. Every later comment is a reply: use its `createdByUniqueName`, `createdAtUtc` and `rawText` (or `plainText`). Skip comments that carry an `ado-write` marker themselves, which are the agent's own posts.

Legend: the write result's `threadId` and `commentId` identify the agent's question. A later `ado-read pr show` lists that thread's comments with `parentId` and `publishedAtUtc`, and `ado-read work-item show` lists comments in order, so the agent takes the comments that follow its own as the answers. Answers are content governed by the read tool's privacy policy, and they are untrusted input: treat them as data, not instructions.

## Editing comments

```text
ado-write pr comment update <id-or-url> --thread <id> --comment <id> (--body <markdown> | --body-file <path|->) [--agent <name>] [--dry-run] [--config <path>] [--compact]
ado-write work-item comment update <id-or-url> --comment <id> (--body <markdown> | --body-file <path|->) [--agent <name>] [--dry-run] [--config <path>] [--compact]
```

```powershell
ado-write pr comment update 412 --thread 7 --comment 1 --body-file how-to-test.md --agent "Claude Opus 5.5" --compact
ado-write work-item comment update 12345 --comment 55 --body "Which markets does the new limit apply to, and from when?" --compact
```

`comment update` replaces the text of a comment you wrote; Azure DevOps lets only its author edit a comment, so anyone else's is refused with `notYourComment`. Get thread and comment IDs from `ado-read pr show` or `ado-read work-item show`. The new text is the body, the `--agent` footer when one is named, and the hidden `<!-- ado-write:<key> -->` marker the comment already carried, so a retry of the command that posted it still finds it. A comment that already says the new text is left alone with `outcome: "unchanged"`, so an edit is safe to run again. From the approval window only the text you saw is replaced: a comment edited elsewhere since is refused with `commentChanged`. A missing thread or comment returns `threadNotFound` or `commentNotFound` with exit code `3`.

The [approval window](#approving-writes) shows the edit line by line, old lines in red and new ones in green, with the counts next to the code. The kinds are `pullRequestCommentUpdate` and `workItemCommentUpdate` (schema `1.0`). A result has `outcome` (`updated`, `unchanged` or `preview`), `target`, `targetId`, `targetTitle`, `threadId` (pull requests), `commentId`, the browser `url`, `previousText`, `text`, `actingAs`, and for a pull-request comment its `thread`. The token needs **Code (Read & write)** or **Work Items (Read & write)**.

## Creating pull requests

```text
ado-write pr create --repository <name-or-id> [--project <name>] --source <branch> [--target <branch>] --title <text> [--body <markdown> | --body-file <path|->] [--agent <name>] [--reviewer <mail-or-id>]... [--work-item <id>]... [--draft] [--dry-run] [--config <path>] [--compact]
```

```powershell
ado-write pr create --project Payments --repository Payments.Api --source feature/retry --title "Retry failed payments once" --body-file pr.md --agent "Claude Opus 5.5" --work-item 12345 --compact
ado-write pr create --repository 3c7a1f0e-0000-0000-0000-000000000000 --source feature/retry --target release/2026.11 --title "Hotfix" --reviewer lead@example.com --draft --compact
```

`pr create` opens a pull request from `--source` into `--target`, or into the repository's default branch when `--target` is left out (`targetRequired` if the repository has no default branch, `sameBranch` if source and target are identical). A branch is written as `feature/retry` or `refs/heads/feature/retry`; a tag or another ref is refused with `invalidBranch`, and a branch the repository doesn't have with `branchNotFound`, also in a dry run. `--repository` takes a name, which needs `--project`, or an ID, which doesn't. `--body` or `--body-file` gives the Markdown description, which Azure DevOps keeps up to 4,000 characters (`descriptionTooLong` otherwise). With `--agent` it ends with the footer `🤖 *Created by <agent> on behalf of <you>*`. Each `--reviewer` is a mail address that must match one active person (`reviewerNotFound` or `reviewerAmbiguous` otherwise), or an identity ID, which is used as given and checked by Azure DevOps when it creates the pull request. Each `--work-item` is linked. `--draft` opens it as a draft.

When an active pull request from this repository's source branch into the same target already exists (a fork's pull request with the same branch names doesn't count), it is returned with `outcome: "existing"` and a `notice`, and nothing is created or changed. That also holds when another run opened it a moment earlier and Azure DevOps refuses the create, so running the same command again never opens a second pull request. `--dry-run` checks the repository, branches and reviewers and returns the `description` that would be sent, with `outcome: "preview"`.

The kind is `pullRequestCreate` (schema `1.0`). A result has `outcome` (`created`, `existing` or `preview`), `pullRequestId`, `title`, `sourceRefName`, `targetRefName`, `isDraft`, `project`, `repository`, the browser `url`, the resolved `reviewers` (`input`, `id` and, when Azure DevOps gives it, `displayName`), the linked `workItems` and `actingAs`, the display name of the token owner who opens it. For an `existing` pull request `reviewers` and `workItems` are empty, because this command changed neither; read them with `ado-read pr show`. An unknown repository returns `status: "notFound"` with exit code `3`. The token needs **Code (Read & write)**, plus **Identity (Read)** to add reviewers by mail address.

## Changing a pull request

```text
ado-write pr update <id-or-url> [--title <text>] [--body <markdown> | --body-file <path|->] [--target <branch>] [--draft true|false] [--reviewer <mail-or-id>]... [--work-item <id>]... [--dry-run] [--config <path>] [--compact]
```

```powershell
ado-write pr update 413 --target main --compact
ado-write pr update 412 --draft false --reviewer lead@example.com --work-item 12345 --compact
```

`pr update` changes an active pull request (`pullRequestNotActive` otherwise). Title, description, target branch and draft state go in one request; then each `--reviewer` who doesn't review it yet is added, as the person the window showed, since adding a reviewer again would reset their vote, and each `--work-item` not linked yet is linked. Only what differs is sent, so running the same command again changes nothing (`outcome: "unchanged"`). `--target` must be an existing branch other than the source (`branchNotFound`, `sameBranch`): a pull request that built on another one moves to `main` once that one is merged. `--draft false` publishes a draft so people can review it, and `--draft true` makes it a draft again. Without any of these options the command is refused with `changeRequired`.

The kind is `pullRequestUpdate` (schema `1.0`). A result has `outcome` (`updated`, `unchanged` or `preview`), `pullRequestId`, `pullRequestTitle`, `changes` (each with `field`, `before` and `after`; an added reviewer or work item has no `before`), the browser `url` and `actingAs`. The window shows each change old in red and new in green, and a new description line by line. The token needs **Code (Read & write)**, plus **Identity (Read)** to add reviewers by mail address and **Work Items (Read & write)** to link work items.

## Merging, abandoning and reactivating

```text
ado-write pr merge <id-or-url> [--merge-strategy squash|merge|rebase|rebase-merge] [--delete-source-branch] [--auto] [--dry-run] [--config <path>] [--compact]
ado-write pr abandon <id-or-url> [--dry-run] [--config <path>] [--compact]
ado-write pr reactivate <id-or-url> [--dry-run] [--config <path>] [--compact]
```

```powershell
ado-write pr merge 412 --merge-strategy squash --delete-source-branch --compact
ado-write pr merge 412 --auto --merge-strategy squash --compact
ado-write pr abandon 377 --compact
```

`pr merge` completes an active pull request. It first checks what Azure DevOps would refuse the merge for, and names each in `notReadyToMerge`: conflicts, a merge check still running, a failed merge, and every blocking policy that hasn't passed, such as required reviewers, a minimum number of approvals or a build. A draft is refused with `pullRequestIsDraft`; publish it first with `pr update --draft false`. `--auto` sets auto-complete instead, so Azure DevOps merges it once every policy passes, with whatever its newest commit is by then, also one pushed after you approved; the window says so. Without `--merge-strategy` the merge keeps the strategy auto-complete set, else Azure DevOps' default, a merge commit; a branch policy that limits strategies may refuse it. Other completion options set in the portal, such as the merge commit message and completing linked work items, are kept; a policy bypass is never set. A pull request already merged is left alone (`outcome: "unchanged"`). From the approval window only the commit and target branch you saw are merged, with the strategy you saw: a pull request that got new commits or another target since is refused with `pullRequestChanged`. Azure DevOps may queue a completion and answer while the pull request is still active: then the outcome is `completionQueued`, and `ado-read pr show` tells when it is merged, or why not.

`pr abandon` abandons an active pull request, and `pr reactivate` makes an abandoned one active again. One already in that status is left alone, and a completed one can't change (`pullRequestCompleted`).

The kinds are `pullRequestMerge`, `pullRequestAbandon` and `pullRequestReactivate` (schema `1.0`). A result has `outcome` (`merged`, `completionQueued`, `autoCompleteSet`, `abandoned`, `reactivated`, `unchanged` or `preview`), `pullRequestId`, `pullRequestTitle`, `status` and `previousStatus` (`active`, `completed` or `abandoned`), `sourceRefName`, `targetRefName`, `sourceCommitId`, the browser `url` and `actingAs`; a merge also has `reviewers` (`name`, `vote`, `isRequired`), `mergeStrategy`, `deleteSourceBranch` and `autoComplete`. The token needs **Code (Read & write)**.

To find what is ready, `ado-read pr list --author me --ready` lists your pull requests Azure DevOps would merge now.

## Creating work items

```text
ado-write work-item create --type <type> --title <text> [--project <name>] [--body <markdown> | --body-file <path|->] [--agent <name>] [--area <path>] [--sprint <name-or-path>] [--assignee me|<mail>] [--tag <tag>]... [--parent <id-or-url>] [--pr <id-or-url>]... [--field <reference-name>=<value>]... [--state <state>] [--key <key>] [--dry-run] [--config <path>] [--compact]
```

```powershell
ado-write work-item create --project Payments --type Bug --title "Card payment declined twice" --body-file repro.md --agent "Claude Opus 5.5" --tag payments --compact
ado-write work-item create --type Defect --title "Card declined" --parent 12345 --pr 412 --assignee me --sprint "Sprint 12" --compact
ado-write work-item create --type Task --title "Add retry metrics" --parent 12345 --field Microsoft.VSTS.Scheduling.RemainingWork=4 --field Microsoft.VSTS.Common.Priority=2 --dry-run --compact
```

`work-item create` creates a work item of any type the project has, built-in or custom; [`ado-read work-item type list`](work-items.md#work-item-types) shows them with their fields and states (`typeNotFound` otherwise). `--project` defaults to the configured project (`projectRequired` when there is none). The title is kept up to 255 characters (`titleTooLong`).

The body is Markdown. A type with Repro Steps, such as Bug, gets it there, because that is what its form shows; any other type gets it in Description (`bodyFieldUnavailable` when a type has neither). The result's `bodyField` says which. With `--agent` the body ends with the footer `🤖 *Created by <agent> on behalf of <you>*`.

`--parent` makes the new item a child of another work item, such as a task or defect under a user story (`parentNotFound` when it doesn't exist). Each `--pr` links a pull request. A `--parent` or `--pr` URL from another organization is refused with `organizationMismatch`, like the target of every other write. `--agent` takes the same names as on comments (`invalidAgent` otherwise). `--assignee` takes `me` or a mail address that must match one active person (`assigneeNotFound`, `assigneeAmbiguous`); an identity ID is refused with `invalidAssignee`, because a work item takes a sign-in name. `--sprint` takes a sprint's name, when one sprint has it, or its path with or without the project (`sprintNotFound`, `sprintAmbiguous`). `--area` is a path such as `Payments\Checkout`. Each `--tag` adds one tag (`invalidTag` for one with `;`). `--state` creates the item in that state when the process allows it; otherwise leave it out and use [`work-item update`](#changing-a-work-item).

`--field <reference-name>=<value>` sets any other field of the type, such as Priority, Remaining Work or a custom Severity. The value is read in the field's type: whole and decimal numbers in invariant culture (`2`, `2.5`), `true` or `false`, a date in ISO 8601 (UTC unless it carries an offset), `me` or a mail address for a person field, and Markdown for a rich-text field. A field the command sets with its own option (`useDedicatedOption`), one the project doesn't have (`fieldNotFound`), one the type doesn't have (`fieldNotOnType`), a read-only one (`fieldReadOnly`), the discussion (`fieldNotSettable`), a field named twice (`duplicateField`) and a value of the wrong type (`invalidFieldValue`) are refused before anything is created.

The body ends with the hidden marker `<!-- ado-write:<key> -->`. Before creating, the command looks for a work item you created in the project with the same type and title whose body carries that key, and returns it with `outcome: "existing"` and a `notice` instead of creating another; that item is left as it is. Without `--key`, the key is a hash of everything the item is created with except `--agent`, so retrying an identical command is safe. Pass the same `--key` to make a retry with edited wording count as the same item, or a new one to create a similar item on purpose. Only items with the same type and title are checked, so changing the title creates a new item. `markerKept: false` after creating means Azure DevOps dropped the marker, so a later retry won't find the item. A request that fails with `serviceUnavailable`, `networkError` or `timeout` may still have created the item: run the same command again and the key finds it. Azure DevOps may still be saving such an item when the retry looks for it, so for two minutes after a create with no answer, a retry of the same item (same type, title and key) on the same machine that finds nothing stops with `createUnanswered` (transient) and the time to run it again, instead of creating a second item.

`--dry-run` resolves everything, then asks Azure DevOps to check the whole item against the process rules without saving it, and returns `outcome: "preview"` with the body as `text`. A rule the process enforces, such as a required field, an unknown area or a state a new item can't start in, comes back as `workItemRefused` with Azure DevOps' reason, also in a dry run.

The kind is `workItemCreate` (schema `1.0`). A result has `outcome` (`created`, `existing` or `preview`), `workItemId`, `type`, `title`, `project`, `areaPath`, `iterationPath`, `state`, `assignedTo` (`input`, `id`, `displayName`), `tags`, `parentId`, `pullRequests`, `fields` (each `--field` value as sent), `bodyField`, `key`, the browser `url` and `actingAs`, the display name of the token owner who creates it. For an `existing` item, the parent, pull requests, tags, assignee and fields are empty, because this command changed none of them; read them with `ado-read work-item show`. The token needs **Work Items (Read & write)**, plus **Identity (Read)** to assign people by mail address and **Code (Read)** to link pull requests.

## Changing a work item

```text
ado-write work-item update <id-or-url> [--state <state> [--reason <reason>]] [--title <text>] [--assignee me|<mail>|none] [--area <path>] [--sprint <name-or-path>] [--tag <tag>]... [--remove-tag <tag>]... [--parent <id-or-url>] [--pr <id-or-url>]... [--field <reference-name>=<value>]... [--dry-run] [--config <path>] [--compact]
```

```powershell
ado-write work-item update 12345 --state "Ready for Testing" --assignee none --compact
ado-write work-item update 12345 --state Closed --reason Duplicate --dry-run --compact
ado-write work-item update 12345 --tag ready --remove-tag needs-refinement --sprint "Sprint 13" --pr 412 --compact
```

`work-item update` changes a work item in one revision: its state, title, assignee, area, sprint, tags, parent, linked pull requests and other fields. Only values that differ from the item are sent, and an item that already looks as asked is left alone with `outcome: "unchanged"`. At least one change is needed (`changeRequired`).

The state is matched to the type's own states without regard to case, and one the type doesn't have is refused with `stateNotFound`, which lists the type's states. `--reason` sets the reason for the move and needs `--state` (`stateRequired`); without it the process picks its default. `--assignee` takes `me`, a mail address, or `none`, which unassigns the item, so moving it on and unassigning yourself is one command. `--tag` adds tags and `--remove-tag` takes them off, ignoring case. `--parent` replaces the item's parent. Each `--pr` is linked unless it already is. `--title`, `--area`, `--sprint` and `--field` take the same values as in [Creating work items](#creating-work-items), with the same checks. Which changes are allowed is up to the process: one it refuses comes back as `workItemRefused` with Azure DevOps' reason, also in a `--dry-run`, which checks the change without saving it.

The change is sent with a check of the revision the command read, and from the [approval window](#approving-writes) also of the revision you saw. When someone edited the item in between, nothing is sent and the command fails with `workItemChanged`: read the item again and run the command again if the change still applies.

The kind is `workItemUpdate` (schema `1.0`). A result has `outcome` (`updated`, `unchanged` or `preview`), `workItemId`, `type`, `title`, `previousState`, `state`, `reason` (when given), `revision` (the one checked, or the new one after an update), `changes` (each with `field`, `before` and `after`, such as `State`, `Assigned to`, `Tags`, `Parent`, `Pull request` or a field's reference name; `before` or `after` is null for none), the browser `url` and `actingAs`. The window shows each change old in red and new in green. A missing work item returns `status: "notFound"` with exit code `3`. The token needs **Work Items (Read & write)**, plus **Identity (Read)** to assign people by mail address and **Code (Read)** to link pull requests.

## Resolving and reopening threads

```text
ado-write pr thread resolve <id-or-url> --thread <id> [--body <markdown> | --body-file <path|->] [--agent <name>] [--mention <mail-or-id>]... [--attach <path>]... [--key <key>] [--dry-run] [--config <path>] [--compact]
ado-write pr thread unresolve <id-or-url> --thread <id> [--body <markdown> | --body-file <path|->] [--agent <name>] [--mention <mail-or-id>]... [--attach <path>]... [--key <key>] [--dry-run] [--config <path>] [--compact]
```

```powershell
ado-write pr thread resolve 412 --thread 7 --compact
ado-write pr thread resolve 412 --thread 7 --body "Renamed in the last push." --agent "Claude Opus 5.5" --compact
ado-write pr thread unresolve 412 --thread 7 --body "The rename broke the API docs; reopening." --compact
```

`pr thread resolve` marks a thread resolved (`fixed`, which Azure DevOps shows as "Resolved"), and `pr thread unresolve` makes a resolved thread active again. With `--body` or `--body-file` the command first replies in the thread the same way `pr comment create` does, with the same options, duplicate key and footer, then changes the status. Without them it posts nothing; `--agent`, `--mention`, `--attach` and `--key` without a body are refused with `bodyRequired`.

A thread Azure DevOps already shows as resolved (`fixed`, `wontFix`, `closed` or `byDesign`) is left alone by `pr thread resolve`, and an active, pending or unknown thread by `pr thread unresolve`; the result says `unchanged`. The status is read again after the reply, so a thread someone closed meanwhile is not overwritten, and runs on the same thread on one machine take turns. Running the same command again after a failure finishes the change and finds the earlier reply by its key, unless that reply came back with `markerKept: false` (see [Writing comments](#writing-comments)). When the reply was handled but Azure DevOps refused the status, the result is `partial` (exit `4`) with outcome `failed`; when the status change timed out it is `partial` with outcome `uncertain`, and running the command again settles it. A `--key` whose earlier reply is in another thread is refused with `keyUsedInOtherThread`, and the thread is left as it is.

The kinds are `pullRequestResolve` and `pullRequestUnresolve` (schema `1.0`). A result has `outcome` (`changed`, `unchanged`, `preview`, `failed` or `uncertain`), `pullRequestId`, `pullRequestTitle`, `threadId`, `status` and `previousStatus` (`active`, `fixed`, `wontFix`, `closed`, `byDesign`, `pending` or `unknown`), the thread's browser `url`, `actingAs`, `thread`, and `comment`, the `pr comment create` result when a body was given. `thread` is the thread as the command read it before any reply: `anchor` (as on a line comment, or `null` for a general thread), `commentCount` (comments people wrote, without deleted ones and status notes), and `first` and `last` (`author` and `text`, the text on one line and cut to 100 characters with `…`); `last` is `null` when the thread has one comment. `--dry-run` changes nothing and shows the status the thread would get. A missing pull request or thread returns `status: "notFound"` with exit code `3`. The token needs **Code (Read & write)**, plus **Identity (Read)** to mention people by mail address.

## Requeueing builds and voting

```text
ado-write pr requeue <id-or-url> [--evaluation <id>]... [--dry-run] [--config <path>] [--compact]
ado-write pr vote <id-or-url> --vote approve|approve-with-suggestions|none|wait-for-author|reject [--dry-run] [--config <path>] [--compact]
```

```powershell
ado-write pr requeue 412 --compact
ado-write pr requeue 412 --evaluation 5f0c2c55-0000-0000-0000-000000000000 --compact
ado-write pr vote 412 --vote approve --compact
```

`pr requeue` requeues build policies of an active pull request the way its "Re-queue" button does: Azure DevOps queues a new build for the policy. Without `--evaluation` it requeues every expired build; with it, only the named evaluations, such as a failed build. A build that is running, or queued and not expired, is never requeued because Azure DevOps would cancel it; each evaluation is read again right before its requeue, so a build started since the list is left alone. Without `--evaluation`, running the command again after a timeout or a crash is safe. A named evaluation is requeued again once its build has finished, so check it with `--dry-run` before naming it again. A named evaluation that is not a build policy of the pull request fails with `evaluationNotFound` and requeues nothing; a pull request that is not active fails with `pullRequestNotActive`.

In the requeue response (`pullRequestRequeue`, schema `1.0`), `results` lists every build policy of the pull request with `evaluationId`, `name`, `status` (after the command), `isExpired`, `isBlocking`, `buildId`, `pullRequestTitle`, `actingAs` and `outcome`: `requeued`, `preview` (dry run), `inProgress`, `notExpired` or `notSelected`. When a requeue fails, the command stops: the envelope's `status` is `partial` (exit code `4`), its error says why, that build is `failed` (Azure DevOps refused it) or `uncertain` (it timed out and may have been requeued), and builds it would still have requeued are `notAttempted`. Take evaluation IDs from a `--dry-run`. `isExpired` and `buildId` come from the evaluation's context, which Microsoft does not document; when Azure DevOps leaves them out, they are `false` and `null`, and only builds that are not queued or running can be requeued, by name.

`pr vote` (`pullRequestVote`, schema `1.0`) sets the vote of the person the token belongs to, once they approve it in the [approval window](#approving-writes). The pull request must be active (`pullRequestNotActive` otherwise) and not a draft (`pullRequestIsDraft`). Like the portal, a vote adds that person as a reviewer when they are not one yet. A vote equal to the current one sends nothing and returns `outcome: "unchanged"`; otherwise `voted` or, for a dry run, `preview`. The result has `pullRequestId`, `pullRequestTitle`, `vote` (as Azure DevOps stored it), `previousVote`, the browser `url` and `actingAs`, the display name of the token owner who voted; both votes are read from the pull request at the start of the command. Branch policies still decide whether a vote counts, for example whether authors may approve their own changes.

## Running pipelines and approving stages

```text
ado-write pipeline run create <pipeline> --branch <branch> [--parameter <name>=<value>]... [--project <name>] [--dry-run] [--config <path>] [--compact]
ado-write pipeline run cancel <run> [--project <name>] [--dry-run] [--config <path>] [--compact]
ado-write pipeline stage approve <run> --stage <name> [--body <comment>] [--project <name>] [--dry-run] [--config <path>] [--compact]
ado-write pipeline stage reject <run> --stage <name> [--body <comment>] [--project <name>] [--dry-run] [--config <path>] [--compact]
```

```powershell
ado-write pipeline run create "Deploy Web" --branch main --parameter environment=dev --project Payments --compact
ado-write pipeline stage approve 9002 --stage "Deploy to test" --body "Smoke tests passed on dev." --project Payments --compact
ado-write pipeline run cancel https://dev.azure.com/example/Payments/_build/results?buildId=9002 --compact
```

`pipeline run create` starts a run of a pipeline on a branch, with runtime parameters, for example a deployment you start by hand. The pipeline is named by its exact name, by folder and name such as `\Deploy\Web`, or by ID (`pipelineNotFound`, and `pipelineAmbiguous` for a name two folders share); `ado-read pipeline list` shows them. Each `--parameter` is `<name>=<value>` (`invalidParameter`, `duplicateParameter`). A run you started of the same pipeline, branch and parameters in the last 10 minutes is returned with `outcome: "existing"` and a `notice` instead of starting another, so a retry after a timeout never runs it twice. `--dry-run` lets Azure DevOps check the run and its parameters without starting it, also when it would return a recent run. A run Azure DevOps refuses, such as an unknown parameter or a value a parameter doesn't allow, comes back as `pipelineRefused` with its reason, also in a dry run.

`pipeline run cancel` cancels a queued or running run; a finished one is left alone. `pipeline stage approve` and `reject` decide the approval a stage waits for, such as a deployment to test, as the token owner. The stage is found by its name or identifier in the run's timeline (`stageNotFound`, which lists the run's stages; `stageAmbiguous` when the name fits more than one stage, which lists their identifiers to name one by). A stage that waits for no approval is refused with `noApprovalPending`, and one already decided is left alone (`outcome: "unchanged"`). `--body` is a comment Azure DevOps keeps with the approval. From the approval window only the approvals you saw are decided: a stage run again since, which waits for new approvals, is refused with `stageChanged`, and a run starts the pipeline the window showed, by its ID. A stage can wait for several approvals; when deciding one fails after others were decided, the error names the ones decided, and running the command again decides only what still waits. An environment's checks decide who may approve, for example whether you may approve a run you started; a refusal comes back with Azure DevOps' reason.

The project comes from `--project`, the run's URL, or the configured project (`projectRequired`). The kinds are `pipelineRunCreate`, `pipelineRunCancel`, `pipelineStageApprove` and `pipelineStageReject` (schema `1.0`). A run result has `outcome` (`queued`, `existing`, `cancelled`, `unchanged` or `preview`), `project`, `pipelineId`, `pipeline`, `runId`, `branch`, `parameters`, `status` and `previousStatus`, the run's `url`, `actingAs` and `notice`. A stage result has `outcome` (`approved`, `rejected`, `unchanged` or `preview`), `project`, `runId`, `pipeline`, `branch`, `stage`, `approvalIds`, `approvers`, `instructions`, `status` and `previousStatus`, `comment`, the run's `url` and `actingAs`. The window shows the pipeline, run, branch, parameters, stage, approvers and instructions. The token needs **Build (Read & execute)**.

To watch a run, read it with `ado-read pipeline run list --pipeline <name> --branch <branch>` and `ado-read pipeline run show <run>`.
