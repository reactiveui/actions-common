<div align="center">

# actions-common

[![Build](https://img.shields.io/github/actions/workflow/status/reactiveui/actions-common/ci.yml?branch=main&label=build&logo=githubactions&logoColor=white)](https://github.com/reactiveui/actions-common/actions/workflows/ci.yml)
[![License](https://img.shields.io/github/license/reactiveui/actions-common?color=blue)](LICENSE)
[![Discussions](https://img.shields.io/badge/discussions-ask%20a%20question-8A2BE2?logo=github&logoColor=white)](https://github.com/reactiveui/ReactiveUI/discussions)

</div>

## What is actions-common?

This repository provides the workflows ReactiveUI projects share for builds, tests, code scans and releases. Composite actions package steps that workflows can reuse.

## Quick start

Call a reusable workflow from a job in your repository. Pin it to a commit SHA on `main`. Renovate updates that pin. The workflow files list their inputs and secrets.

```yaml
name: CI
on: [push, pull_request]

jobs:
  build:
    permissions:
      contents: read
      actions: write
      pull-requests: write
      security-events: write
    uses: reactiveui/actions-common/.github/workflows/workflow-common-setup-and-build.yml@<sha> # main
    with:
      solutionFile: MyProject.slnx
    secrets:
      CODECOV_TOKEN: ${{ secrets.CODECOV_TOKEN }}
      SONAR_TOKEN: ${{ secrets.SONAR_TOKEN }}
      SNYK_TOKEN: ${{ secrets.SNYK_TOKEN }}
      SNYK_ORG_ID: ${{ secrets.SNYK_ORG_ID }}
```

## Workflows

| Workflow | What it does |
| --- | --- |
| [Build and test](.github/workflows/workflow-common-setup-and-build.yml) | Builds and tests on Windows x64, Windows Arm64, and Linux. Adds macOS on Apple silicon when the affected projects target Apple platforms. Merges coverage and runs Codecov, SonarCloud, Snyk, CodeQL, and a NuGet vulnerability audit. |
| [Native AOT smoke test](.github/workflows/workflow-common-aot-smoke.yml) | Publishes and runs a small Native AOT app on Windows and Linux, plus macOS when Apple targets are detected. |
| [Apple API baselines](.github/workflows/workflow-common-publicapi-apple-baselines.yml) | Regenerates public API baselines for Apple target frameworks on macOS. |
| [Single runner build](.github/workflows/workflow-common-build-and-test.yml) | Builds and tests on the runner named by the caller. |
| [CodeQL](.github/workflows/workflow-common-codeql.yml) | Scans C#, GitHub Actions, and optionally JavaScript and TypeScript. Set `csharpFileBasedApps` to trace file-based apps instead of a solution. A solution is read without building it. Set `csharpBuildMode` to `manual` to trace a build instead (`codeqlCSharpBuildMode` on the build and test workflow). The GitHub Actions job also audits workflows with zizmor and sends its findings to code scanning. Set `auditWorkflows` to false to turn that off. |
| [SonarCloud for file-based apps](.github/workflows/workflow-common-sonarcloud-file-based-apps.yml) | Builds the apps selected by `apps` or runs a repository `buildScript`. Set `testApp` to collect coverage. |
| [Snyk](.github/workflows/workflow-common-snyk.yml) and [PR comment](.github/workflows/workflow-common-snyk-pr-comment.yml) | Scans dependencies, source, secrets, infrastructure, and containers as configured. Findings fail the check after the scans finish. The PR comment still posts the report. |
| [OpenSSF Scorecard](.github/workflows/workflow-common-scorecard.yml) | Checks the repository's supply-chain security practices. |
| [Signed release](.github/workflows/workflow-common-release.yml) and [unsigned release](.github/workflows/workflow-common-release-unsigned.yml) | Chooses a version and builds NuGet packages. Writes a CycloneDX SBOM for each package and stores it inside the package. The signed workflow then signs them. Set `generateSbom: false` to turn the SBOM off. |
| [GitHub release](.github/workflows/workflow-common-create-release.yml) and [package publishing](.github/workflows/workflow-common-publish-github-packages.yml) | Creates a release and tag with the packages and their SBOM files attached, or pushes packages to GitHub Packages. |
| [Release train](.github/workflows/release-train.yml) | Releases repositories in the order defined by their dependencies in [release-train.json](build/release-train.json). |
| [Lock inactive threads](.github/workflows/workflow-common-lock-threads.yml) | Locks inactive GitHub threads. |
| [Rerun jobs that got no runner](.github/workflows/workflow-common-rerun-unstarted-jobs.yml) | Starts a failed run again when every job that did not succeed was never taken by a runner. |

### Jobs that get no runner

GitHub cancels a job that waited too long for a runner, most often a macOS one, and the run fails. Add this workflow to a repository to start such a run again after ten minutes, up to `maxAttempts` times (default 30). It keeps the jobs that passed. It leaves a run alone when a job ran and failed, when a later run is on the same branch, or when the run came from a fork. `gateJobs` names the jobs that only fail because another job did not succeed (default `ci-result`).

```yaml
name: Rerun jobs that got no runner
on:
  workflow_run:
    workflows: [CI]
    types: [completed]

permissions: {}

jobs:
  rerun:
    permissions:
      actions: write
    uses: reactiveui/actions-common/.github/workflows/workflow-common-rerun-unstarted-jobs.yml@<sha> # main
```

GitHub starts a `workflow_run` workflow from the file on the default branch, so it works once that file is merged.

## Build and test options

Use `linuxPackages`, `macosPackages` or `windowsPackages` for space-separated apt, Homebrew or Chocolatey packages. Set `setupApp` to a C# file relative to the checkout. Each desktop build runs it after installing packages.

Device tests require `performTests` and a configured launcher. The workflow checks affected project names, package IDs and target frameworks to select devices. Apple jobs also require an Apple target in the checkout.

| Input | What runs |
| --- | --- |
| `androidTestProject` | Android instrumentation project on a Linux emulator. `androidTestFramework` defaults to `net11.0-android`. |
| `iosTestProject`, `tvosTestProject` | iPhone and Apple TV simulators on the selected macOS runner and Xcode version. Both can use the same launcher. |
| `watchosTestScheme` | A shared Xcode test scheme at the checkout root on an Apple Watch simulator. |

Launcher project paths are relative to the checkout. The workflow sets `AndroidDeviceTarget` or `AppleDeviceTarget` for device builds so desktop builds can keep their usual target frameworks.

### macOS

GitHub has few macOS runners to hand out, so one job does all the macOS work: it builds, tests and then builds the example apps. It runs on Apple silicon, on the image that has the Xcode version the .NET Apple workloads require.

GitHub cancels a macOS job that waited about 15 minutes for a runner. The workflow then tries again by itself, in the same run: "Build and test on macOS (second try)" starts only when no runner took the first job, and a third and a fourth try follow the same way, with no wait in between. Four tries give GitHub about an hour to find a runner. On a run where the first job gets a runner, the other three are skipped. A job that ran and failed is never tried again. The "macOS result" job fails the run unless one try passed.

GitHub reports the whole workflow as `abandoned` when a try got no runner, even when a later try passed. The `ci-result` action then reads the jobs of the run attempt. It passes only when every finished job passed or was skipped, apart from tries that got no runner and were replaced. A public repository needs no permission for this. A private repository must give the job that runs `ci-result` `actions: read`, or the check fails.

Intel Macs are near the end of their support, so no job runs on one by default. A repository that still needs an Intel build sets `macosIntelRunner` to an Intel image label, such as `macos-15-intel`. That adds a second job, "Build and test on macOS Intel", which builds and tests there.

### Example apps

Packaging example apps (trimming, AOT, R8, `wasm-opt`) can need more memory than a test job has to spare. Set `examplesSolutionFile` to a solution or solution filter of the examples, and give `solutionFile` one that leaves them out. The examples then build without tests: in their own jobs on Linux and Windows x64, and for Apple targets in the macOS job after its tests. The Linux job also audits their NuGet packages. CodeQL, SonarCloud and Snyk restore and analyze `solutionFile` only.

### How tests run

`dotnet-build` turns off MSBuild node reuse, so no build worker stays in memory through the test step that follows it.

`dotnet-test` runs `dotnet test --solution`, which evaluates the projects itself and then starts them. Set `runTestApplicationsDirectly` to `true` to try the other way: the action asks MSBuild once for the test applications and runs the built applications with `dotnet test --test-modules`. A test project with launch settings, `RunArguments` or its own `RunWorkingDirectory` makes that run use `dotnet test --solution` instead, and the log says so. The two ways can start a different number of test applications at once, so compare the peak memory in the two job summaries before you keep it on.

### Package audit and timeouts

The Linux build lists NuGet packages that have a known vulnerability or are deprecated. It needs no secret, so it also runs on pull requests from forks.

| Input | What it does |
| --- | --- |
| `auditNuGetPackages` | Runs the audit. Defaults to true. |
| `nugetAuditFailLevel` | Lowest severity that fails the run: `low`, `moderate`, `high` or `critical`. Defaults to `high`. `none` reports without failing. |
| `jobTimeoutMinutes` | Minutes before a build, test or analysis job is cancelled. Defaults to 180. |

## Job summaries and logs

Each action writes its result to the run's summary page: build steps and times, test results with coverage, changed areas, the NuGet audit, Codecov, SonarCloud, Snyk, signing and releases. Job logs mark each step with a tick, a cross or a caution sign and the time it took.

The build and test summaries also show the peak memory of each step against the runner's memory, with the processes that used most of it. The number adds the working sets of every process, so shared pages count more than once. `dotnet-build-uno` does not measure memory.

## Composite actions

| Area | What the [actions](.github/actions) do |
| --- | --- |
| .NET | `dotnet-environment` installs SDKs and restores workloads. On Windows it runs `windows-nuget-folders`, which puts NuGet's packages, HTTP cache and scratch files on the work drive, because the system drive is too small for a large restore. `dotnet-build` builds with the .NET CLI. `dotnet-build-uno` builds Uno solutions with MSBuild. `dotnet-test` runs tests and collects coverage. |
| Build setup | `setup-build-dependencies` installs system packages and runs the setup app. `dotnet-build-file-based-apps` accepts one glob per line and excludes matches prefixed with `!`. |
| Device tests | `android-emulator-test` runs tests on Android. `apple-simulator-test` runs tests on iOS, tvOS or watchOS. `windows-app-runtime` installs the runtime WinUI tests need. |
| Reporting | `codecov-upload` sends every coverage report to Codecov in one request, without Codecov's own uploader. `sonarcloud` runs the scanner and checks its quality gate. `snyk-scans` runs the enabled scans and saves the report. A scan of a product the Snyk organisation has not turned on, such as Snyk Secrets, is shown as skipped. |
| Versioning and releases | `minver` derives versions from Git tags. `compute-version-and-tag` picks the next release version. `source-ref-checkout` switches a full-history checkout to the branch, tag or commit a release builds from. `simplysign` signs and verifies NuGet packages using the latest stable SafeSign. |
| CI checks | `detect-changes` selects Apple builds and device tests. `ci-result` combines job results into one required check. `rerun-unstarted-jobs` starts a failed run again when its jobs got no runner. `validate-scripts` compiles the action scripts in parallel. `lint-workflows` runs actionlint on the workflows. `audit-workflows` runs zizmor on the workflows and actions. |
| Security | `nuget-audit` lists vulnerable and deprecated NuGet packages and fails at a chosen severity. `sbom-generate` writes a CycloneDX 1.6 SBOM for each packed package from the restored NuGet graph, with no network access. |

### SBOM

Each released package carries its software bill of materials at `sbom/bom.cdx.json`. The same file is attached to the GitHub release as `PackageId.Version.cdx.json`.

- It lists every package the restore resolved, direct and transitive, with its version, SHA-512, licence and source repository.
- Packages that only build the project, such as analyzers and SourceLink, have the scope `excluded`. A consumer of the package does not receive them.
- A package whose project cannot be found lists only the dependencies it declares, and the run warns about it.
- `release.cdx.json` covers every package of the release in one document. It is attached to the GitHub release too.

### Attestations

The release workflows create two GitHub artifact attestations for the packages, after signing: their build provenance, and the release SBOM. Each is a signed statement that names the packages by SHA-256 and the workflow run that built them.

The jobs that call a release workflow or the release creation workflow must grant two permissions, or the run stops at startup:

```yaml
jobs:
  release:
    permissions:
      contents: read
      id-token: write
      attestations: write
    uses: reactiveui/actions-common/.github/workflows/workflow-common-release.yml@<commit SHA>

  create-release:
    needs: [release, publish-nuget]
    permissions:
      contents: write
      id-token: write
      attestations: write
    uses: reactiveui/actions-common/.github/workflows/workflow-common-create-release.yml@<commit SHA>
```

Verify a package downloaded from a GitHub release:

```
gh attestation verify ReactiveUI.28.1.0.nupkg --repo reactiveui/ReactiveUI
gh attestation verify ReactiveUI.28.1.0.nupkg --repo reactiveui/ReactiveUI --predicate-type https://cyclonedx.org/bom
```

Those attestations cover the author-signed packages on the GitHub release. nuget.org adds its own signature to each package, so the copy it serves has a different SHA-256. The release creation workflow covers those copies too, after the GitHub release exists:

- `nuget-org-package-digests` waits up to `nugetOrgTimeoutMinutes` (default 15) for nuget.org to serve each package.
- It compares every part of the nuget.org copy, except the signature part, with the package the run built.
- A copy with the same content gets the same two attestations, so a package from nuget.org or from the NuGet cache verifies with the commands above.
- A copy with other content is not attested, and the run warns. This means an earlier run pushed that version and the push skipped the duplicate.
- A package nuget.org does not serve in time is skipped with a warning.

Set `attestPackages: false` on a release workflow or `attestNuGetOrgPackages: false` on the release creation workflow to skip the attestations; the permissions are still needed. Turn `attestNuGetOrgPackages` off where the packages do not go to nuget.org.

## Contribute

Workflow YAML wires jobs and steps together. Action logic lives in single-file C# apps beside each `action.yml`. The actions install the .NET 11 SDK and run those apps with `dotnet run --file`.

Use [GitHubActions.cs](.github/actions/GitHubActions.cs) for coloured log groups, tick and cross status lines, annotations, masks, job summary tables and multiline outputs. Set `NO_COLOR=1` to disable colour.

Use `dotnet build path/to/action.cs` to compile an action script locally. See [AGENTS.md](AGENTS.md) for repository conventions and the [ReactiveUI contribution guide](https://www.reactiveui.net/contribute/) for how to contribute.

## Sponsors

Thanks to [JetBrains](https://www.jetbrains.com/community/opensource/), [Anthropic](https://claude.com/contact-sales/claude-for-oss), [OpenAI](https://developers.openai.com/community/codex-for-oss), and [Snyk](https://snyk.io/open-source/) for supporting ReactiveUI.
