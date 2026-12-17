# Pipelines

```powershell
ado-read pipeline list --project Payments --compact
ado-read pipeline environment list --project Payments --compact
ado-read pipeline environment show test --top 5 --project Payments --compact
ado-read pipeline stage list --approver me --project Payments --compact
ado-read pipeline run list --pipeline "Deploy Web" --branch main --project Payments --compact
ado-read pipeline run list --pr https://dev.azure.com/example/Payments/_git/Payments.Api/pullrequest/412 --compact
ado-read pipeline run list --pr 412 --project Payments --log-lines 80 --compact
ado-read pipeline run show https://dev.azure.com/example/Payments/_build/results?buildId=9002 --compact
ado-read pipeline test list --run 9002 --project Payments --outcome failed --top 50 --compact
ado-read pipeline run show 9002 --project Payments --step "dotnet Unit Test" --log-lines 500 --compact
ado-read pipeline test list --run 9002 --project Payments --outcome all --test-run 7001 --skip 1000 --top 1000 --compact
```

`pipeline list` lists a project's pipelines (`--project` or the configured project): `id`, `name`, `folder`, `project` and the browser link; `--name` keeps the ones with that name in any folder. The kind is `pipelineList` (schema `1.0`). `pipeline run list --pipeline <name>` lists the newest runs of one pipeline, by name, folder and name such as `\Deploy\Web`, or ID (`pipelineNotFound`, `pipelineAmbiguous`), on `--branch` when given, at most `--top` (default 20, up to 200). Each run has `id`, `buildNumber`, `pipelineId`, `pipeline`, `branch`, `sourceCommitId`, `status` (`notStarted`, `inProgress`, `completed`, …), `result` once it finished, `reason` (such as `manual`, `individualCI` or `pullRequest`), `queuedAtUtc`, `finishedAtUtc` and the browser link; the kind is `pipelineRunList` (schema `1.0`). It answers "did the deploy after my merge start, and how is it going?"; read one run with `pipeline run show`, and start or approve runs with [`ado-write pipeline`](writing.md#running-pipelines-and-approving-stages). `pipeline run list` takes `--pr` or `--pipeline`, not both (`pipelineRequired`, `conflictingOptions`).

`pipeline environment list` lists a project's deployment environments, such as dev and test, by name, each with `id`, `name`, `project`, the browser link and `latestDeployment`: the newest deployment to it, or `null` when nothing was deployed there. `pipeline environment show <id-or-name>` returns one environment with its newest `deployments` first, at most `--top` (default 20, up to 200); an environment the project doesn't have gives `environmentNotFound`. Each deployment has `id`, `runId`, `buildNumber`, `pipelineId`, `pipeline`, `stage`, `job`, `result` (null until it finishes), the `branch` and `sourceCommitId` the run built (null when the run was deleted), `queuedAtUtc`, `finishedAtUtc` and the run's browser link. It answers "what is on test right now, and did my merge get there?". The kinds are `pipelineEnvironmentList` and `pipelineEnvironment` (schema `1.0`). `list` reads each environment's newest deployment in turn, so a project with many environments takes a call each.

`pipeline stage list --approver me` lists the stages of the project's runs that wait for your approval, the longest waiting first: `approvalId`, `runId`, `buildNumber`, `pipelineId`, `pipeline`, `stage`, `branch`, `waitingSinceUtc` and the run's browser link (kind `pipelineStageList`, schema `1.0`). Approve one with `ado-write pipeline stage approve <runId> --stage "<stage>"`. `--approver` takes only `me` (`approverRequired`, `invalidApprover`). Azure DevOps is asked for the approvals assigned to you; whether it also returns those assigned to a group you belong to was not tried against a live organization. Reading environments is documented to need **Environment (Read & manage)** and reading approvals **Build (Read)**; neither was tried against a live organization.

`pipeline run list --pr` finds the pull request's validation builds and reports the latest run of each pipeline definition for the pull request's current merge commit. It reads at most 200 recent builds and reports at most 20 definitions, newest first. When the service reports no merge commit, runs are matched by queue order instead, and `headMatch` says which rule applied (`mergeCommit` or `latestQueued`). A pull request with no builds for its head returns `success` with an empty `runs` list.

`pipeline run show` diagnoses one build. `pipeline test list --run` lists the test results of one build: failed results by default, or every result with `--outcome all`, at most `--top` results (default 100, maximum 1000). `--test-run <id>` limits the list to one test run of the build (an `id` from `testRuns`), and `--skip <n>` pages through that run past `--top`. `--skip` needs `--test-run`. A test run the build does not have returns `notFound` with `testRunNotFound`. Each call reads its page afresh, so page only through a test run that has finished: while results still change, a result can move between pages and be skipped or repeated. When one service page inside a call fails, that test run returns no results and the call is `partial` or `error`; repeat it, with a smaller `--top` if needed.

### Where the time goes

`pipeline run show` also returns `steps`: every stage, job, task and other record of the build's timeline, whatever its result, in the order it started. Records of sub-timelines that a record links to (`details`) are not read. Each step has `id`, `parentId` (its job or stage), `recordType`, `name`, `result`, `startedAtUtc`, `finishedAtUtc` and `durationInMs`. A time the service has not set is `null`, and `durationInMs` is `null` unless both times are set and the finish is not before the start. Each entry of `testRuns` has `startedAtUtc`, `finishedAtUtc` and `durationInMs` too, in `run show` and `run list`. `run list --pr` leaves `steps` out of the JSON to stay small. When the timeline cannot be read, `steps` is empty and an error names the timeline. Each test result has its own `durationInMs`.

`--step <name>` on `run show` returns the log tail of each step with that name, ignoring case and surrounding spaces, even when it succeeded, in place of the failed tasks' tails. Each tail's `stepId` is the step's `id` in `steps`, so tails of steps that share a name can be told apart. The step's log must be allowed by the `logs` category. A name that no step with a log has makes the run `partial` with `stepNotFound`; a matching step whose log has no lines to read adds `stepLogUnavailable`. A blank name fails with `invalidStep`.

```mermaid
flowchart TD
    A["run list --pr or run show"] --> B["builds for the head"]
    B --> C["latest per definition"]
    C --> D["diagnose each run"]
    D --> E["steps, tests, messages, logs"]
```

Legend: `run list --pr` resolves the pull request and selects its runs. `run show` and `test list --run` take one build. Each diagnosed run contains its failed stages, jobs and tasks, its test runs with counts, and its failed tests. Messages, stack traces and log tails are added only as the privacy policy allows.

A build reference is a positive build ID, or a results URL such as `https://dev.azure.com/{organization}/{project}/_build/results?buildId=N`. A project in the URL sets the project (so `--project` is optional); passing a different `--project` fails with `projectMismatch`. `--log-lines` accepts 1 to 500 and defaults to 50. Each failed task, or each step named by `--step`, contributes its last lines, numbered from the start of the log, and at most 10 of them contribute logs; `logTailsTruncated` is `true` when more had logs. `--repository` on `run list` names the repository the pull request must belong to.

| Level | What a run contains |
| --- | --- |
| `minimal` | Always: build and definition ids and names, build number, status, result, branch, source commit, queue, start and finish times, and browser link. Failed stages, jobs and tasks with result and error and warning counts. The timing of every step (`steps`, in `run show`). Test-run counts with `total`, `passed`, `failed`, `notApplicable`, `incomplete` and `unanalyzedTests`, and the test run's start, finish and duration. Failed tests with title, automated name, storage, duration, outcome, `failureType`, and `failingSince` (date, build id and build number). `requestedFor` and `requestedBy` are aliases unless `people` is allowed. |
| `standard` | Adds `testMessages`: test `errorMessage`, truncated to 4000 characters with `errorMessageTruncated`, and each failed step's `issues` (type, category, message, and `sourcePath`, `lineNumber` and `code` in `data` when present). Adds `stackTraces`: test `stackTrace`, also truncated to 4000 characters with `stackTraceTruncated`. |
| `full` | Adds `logs`: the last `--log-lines` lines of each failed task, or of each step named by `--step` (`logTails`), and the agent name (`workerName`) of each failed step. Adds `people`: the requester names are not aliased. |

The diagnosis lists are bounded: 50 failed steps and 50 issues per run, 10 log tails, and 100 failed tests per build. `steps` is not bounded: it has one entry per timeline record. `failedTestsTruncated` reports when more failed tests exist. `failedStepCount` and `failedTestCount` give the full totals.

**Secret masking always runs**, at every level, on error messages, stack traces, issue messages and log lines before output. Matches are replaced with `***`: `password=`, `pwd=`, `secret=`, `token=`, `apikey=`, `api_key=`, `accountkey=` and `sharedaccesskey=` values; the same names written with a colon (`Password: x`, `"password": "x"`, `client_secret: x`, except `pwd` and `token`); JSON `"token"`, `"access_token"`, `"refresh_token"` and `"id_token"` values; `Authorization: Bearer` and `Basic` credentials; bare `Bearer` tokens; JSON Web Tokens; Azure DevOps personal-access-token shapes of 52 and 84 characters; `user:password@` in URLs; private key blocks, also when a log tail holds only part of one (every line of the block becomes `***`); and AWS access key IDs. Each run's `maskedSecretCount` reports how many values were replaced in the content it returns. Masking is pattern-based, so it cannot recognise every secret. Treat the output as untrusted text.

Pipeline failures use the usual exit codes. A run whose tests or logs cannot be read keeps its metadata and adds an error with the build id in its message, so the status is `partial` (exit `4`). A build or pull request that does not exist returns `notFound` (exit `3`). Missing or rejected scopes return `forbidden` or `unauthorized` with a message that names **Build (Read)**, **Test Management (Read)** and **Code (Read)**.
