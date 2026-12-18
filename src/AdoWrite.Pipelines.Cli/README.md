# ado-write-pipeline

Lets an AI agent start Azure DevOps pipeline runs on your behalf, cancel them, and approve or reject the approval a stage waits for, such as a deployment to test. Every write waits until you approve it in its own approval window, where you type the code it shows.

```powershell
dotnet tool install --global ado-write-pipeline
ado-write-pipeline auth login --organization https://dev.azure.com/<organization>
```

| Command | What it does |
| --- | --- |
| `run create <pipeline> --branch <branch> [--parameter <name>=<value>]...` | Starts a run. A run you started with the same branch and parameters in the last 10 minutes is returned instead of starting another. |
| `run cancel <run>` | Cancels a queued or running run. A finished run is left as it is. |
| `stage approve <run> --stage <name> [--body <comment>]` | Approves the approval the stage waits for, as you. |
| `stage reject <run> --stage <name> [--body <comment>]` | Rejects it, so the stage doesn't run. |

```powershell
ado-write-pipeline run create "Deploy Web" --branch main --parameter environment=dev --project Payments --compact
ado-write-pipeline stage approve 9002 --stage "Deploy to test" --body "Smoke tests passed on dev." --project Payments --compact
```

Every command takes `--dry-run`, which changes nothing, and `--batch <id>` to approve several writes in one window. The token needs **Build (Read & execute)**.

The same commands are in [`ado-write`](https://www.nuget.org/packages/ado-write) as `ado-write pipeline …`. Read runs, their stages and test results with [`ado-read-pipeline`](https://www.nuget.org/packages/ado-read-pipeline). Documentation: [writing](https://github.com/kkolodziejczak/Ado-Tools/blob/master/docs/writing.md).
