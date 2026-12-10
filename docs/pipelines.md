# Pipelines

```powershell
ado-read pipeline run list --pr https://dev.azure.com/example/Payments/_git/Payments.Api/pullrequest/412 --compact
ado-read pipeline run list --pr 412 --project Payments --log-lines 80 --compact
ado-read pipeline run show https://dev.azure.com/example/Payments/_build/results?buildId=9002 --compact
ado-read pipeline test list --run 9002 --project Payments --outcome failed --top 50 --compact
ado-read pipeline run show 9002 --project Payments --step "dotnet Unit Test" --log-lines 500 --compact
ado-read pipeline test list --run 9002 --project Payments --outcome all --test-run 7001 --skip 1000 --top 1000 --compact
```

`pipeline run list --pr` finds the pull request's validation builds and reports the latest run of each pipeline definition for the pull request's current merge commit. It reads at most 200 recent builds and reports at most 20 definitions, newest first. When the service reports no merge commit, runs are matched by queue order instead, and `headMatch` says which rule applied (`mergeCommit` or `latestQueued`). A pull request with no builds for its head returns `success` with an empty `runs` list.

`pipeline run show` diagnoses one build. `pipeline test list --run` lists the test results of one build: failed results by default, or every result with `--outcome all`, at most `--top` results (default 100, maximum 1000). `--test-run <id>` limits the list to one test run of the build (an `id` from `testRuns`), and `--skip <n>` pages through that run past `--top`. `--skip` needs `--test-run`. A test run the build does not have returns `notFound` with `testRunNotFound`.

### Where the time goes

`pipeline run show` also returns `steps`: every stage, job, task and other timeline record, whatever its result, in the order it started. Each step has `id`, `parentId` (its job or stage), `recordType`, `name`, `result`, `startedAtUtc`, `finishedAtUtc` and `durationInMs`. Each entry of `testRuns` has `startedAtUtc`, `finishedAtUtc` and `durationInMs` too, in `run show` and `run list`. `run list --pr` leaves `steps` out to stay small. Each test result has its own `durationInMs`.

`--step <name>` on `run show` returns the log tail of each step with that name, ignoring case, even when it succeeded, in place of the failed tasks' tails. The step's log must be allowed by the `logs` category. A name that no step with a log has makes the run `partial` with `stepNotFound`.

```mermaid
flowchart TD
    A["run list --pr or run show"] --> B["builds for the head"]
    B --> C["latest per definition"]
    C --> D["diagnose each run"]
    D --> E["steps, tests, messages, logs"]
```

Legend: `run list --pr` resolves the pull request and selects its runs. `run show` and `test list --run` take one build. Each diagnosed run contains its failed stages, jobs and tasks, its test runs with counts, and its failed tests. Messages, stack traces and log tails are added only as the privacy policy allows.

A build reference is a positive build ID, or a results URL such as `https://dev.azure.com/{organization}/{project}/_build/results?buildId=N`. A project in the URL sets the project (so `--project` is optional); passing a different `--project` fails with `projectMismatch`. `--log-lines` accepts 1 to 500 and defaults to 50. Each failed task, or each step named by `--step`, contributes its last lines, numbered from the start of the log, and at most 10 of them contribute logs. `--repository` on `run list` names the repository the pull request must belong to.

| Level | What a run contains |
| --- | --- |
| `minimal` | Always: build and definition ids and names, build number, status, result, branch, source commit, queue, start and finish times, and browser link. Failed stages, jobs and tasks with result and error and warning counts. The timing of every step (`steps`, in `run show`). Test-run counts with `total`, `passed`, `failed`, `notApplicable`, `incomplete` and `unanalyzedTests`, and the test run's start, finish and duration. Failed tests with title, automated name, storage, duration, outcome, `failureType`, and `failingSince` (date, build id and build number). `requestedFor` and `requestedBy` are aliases unless `people` is allowed. |
| `standard` | Adds `testMessages`: test `errorMessage`, truncated to 4000 characters with `errorMessageTruncated`, and each failed step's `issues` (type, category, message, and `sourcePath`, `lineNumber` and `code` in `data` when present). Adds `stackTraces`: test `stackTrace`, also truncated to 4000 characters with `stackTraceTruncated`. |
| `full` | Adds `logs`: the last `--log-lines` lines of each failed task, or of each step named by `--step` (`logTails`), and the agent name (`workerName`) of each failed step. Adds `people`: the requester names are not aliased. |

Every list is bounded: 50 failed steps and 50 issues per run, and 100 failed tests per build. `failedTestsTruncated` reports when more failed tests exist. `failedStepCount` and `failedTestCount` give the full totals.

**Secret masking always runs**, at every level, on error messages, stack traces, issue messages and log lines before output. Matches are replaced with `***`: `password=`, `pwd=`, `secret=`, `token=`, `apikey=`, `api_key=`, `accountkey=` and `sharedaccesskey=` values; `Authorization: Bearer` and `Basic` credentials; bare `Bearer` tokens; JSON Web Tokens; Azure DevOps personal-access-token shapes of 52 and 84 characters; `user:password@` in URLs; private key blocks; and AWS access key IDs. Each run's `maskedSecretCount` reports how many values were replaced in the content it returns. Masking is pattern-based, so it cannot recognise every secret. Treat the output as untrusted text.

Pipeline failures use the usual exit codes. A run whose tests or logs cannot be read keeps its metadata and adds an error with the build id in its message, so the status is `partial` (exit `4`). A build or pull request that does not exist returns `notFound` (exit `3`). Missing or rejected scopes return `forbidden` or `unauthorized` with a message that names **Build (Read)**, **Test Management (Read)** and **Code (Read)**.
