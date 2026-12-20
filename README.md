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
| [Build and test](.github/workflows/workflow-common-setup-and-build.yml) | Builds and tests on Windows x64, Windows Arm64, and Linux. Adds macOS when the affected projects target Apple platforms. Merges coverage and runs Codecov, SonarCloud, Snyk, and CodeQL. |
| [Native AOT smoke test](.github/workflows/workflow-common-aot-smoke.yml) | Publishes and runs a small Native AOT app on Windows and Linux, plus macOS when Apple targets are detected. |
| [Apple API baselines](.github/workflows/workflow-common-publicapi-apple-baselines.yml) | Regenerates public API baselines for Apple target frameworks on macOS. |
| [Single runner build](.github/workflows/workflow-common-build-and-test.yml) | Builds and tests on the runner named by the caller. |
| [CodeQL](.github/workflows/workflow-common-codeql.yml) | Scans C#, GitHub Actions, and optionally JavaScript and TypeScript. Set `csharpFileBasedApps` to trace file-based apps instead of a solution. |
| [SonarCloud for file-based apps](.github/workflows/workflow-common-sonarcloud-file-based-apps.yml) | Builds the apps selected by `apps` or runs a repository `buildScript`. Set `testApp` to collect coverage. |
| [Snyk](.github/workflows/workflow-common-snyk.yml) and [PR comment](.github/workflows/workflow-common-snyk-pr-comment.yml) | Scans dependencies, source, secrets, infrastructure, and containers as configured. Findings fail the check after the scans finish. The PR comment still posts the report. |
| [OpenSSF Scorecard](.github/workflows/workflow-common-scorecard.yml) | Checks the repository's supply-chain security practices. |
| [Signed release](.github/workflows/workflow-common-release.yml) and [unsigned release](.github/workflows/workflow-common-release-unsigned.yml) | Chooses a version and builds NuGet packages. The signed workflow also signs them. |
| [GitHub release](.github/workflows/workflow-common-create-release.yml) and [package publishing](.github/workflows/workflow-common-publish-github-packages.yml) | Creates a release and tag, or pushes packages to GitHub Packages. |
| [Release train](.github/workflows/release-train.yml) | Releases repositories in the order defined by their dependencies in [release-train.json](build/release-train.json). |
| [Lock inactive threads](.github/workflows/workflow-common-lock-threads.yml) | Locks inactive GitHub threads. |

## Build and test options

Use `linuxPackages`, `macosPackages` or `windowsPackages` for space-separated apt, Homebrew or Chocolatey packages. Set `setupApp` to a C# file relative to the checkout. Each desktop build runs it after installing packages.

Device tests require `performTests` and a configured launcher. The workflow checks affected project names, package IDs and target frameworks to select devices. Apple jobs also require an Apple target in the checkout.

| Input | What runs |
| --- | --- |
| `androidTestProject` | Android instrumentation project on a Linux emulator. `androidTestFramework` defaults to `net11.0-android`. |
| `iosTestProject`, `tvosTestProject` | iPhone and Apple TV simulators on the selected macOS runner and Xcode version. Both can use the same launcher. |
| `watchosTestScheme` | A shared Xcode test scheme at the checkout root on an Apple Watch simulator. |

Launcher project paths are relative to the checkout. The workflow sets `AndroidDeviceTarget` or `AppleDeviceTarget` for device builds so desktop builds can keep their usual target frameworks.

## Composite actions

| Area | What the [actions](.github/actions) do |
| --- | --- |
| .NET | `dotnet-environment` installs SDKs and restores workloads. `dotnet-build` builds with the .NET CLI. `dotnet-build-uno` builds Uno solutions with MSBuild. `dotnet-test` runs tests and collects coverage. |
| Build setup | `setup-build-dependencies` installs system packages and runs the setup app. `dotnet-build-file-based-apps` accepts one glob per line and excludes matches prefixed with `!`. |
| Device tests | `android-emulator-test` runs tests on Android. `apple-simulator-test` runs tests on iOS, tvOS or watchOS. `windows-app-runtime` installs the runtime WinUI tests need. |
| Reporting | `codecov-upload` uploads coverage. `sonarcloud` runs the scanner and checks its quality gate. `snyk-scans` runs the enabled scans and saves the report. |
| Versioning and releases | `minver` derives versions from Git tags. `compute-version-and-tag` picks the next release version. `simplysign` signs and verifies NuGet packages using the latest stable SafeSign. |
| CI checks | `detect-changes` selects Apple builds and device tests. `ci-result` combines job results into one required check. `validate-scripts` compiles the action scripts. |

## Contribute

Workflow YAML wires jobs and steps together. Action logic lives in single-file C# apps beside each `action.yml`. The actions install the .NET 11 SDK and run those apps with `dotnet run --file`.

Use [GitHubActions.cs](.github/actions/GitHubActions.cs) for coloured log groups, annotations, masks, job summaries and multiline outputs. Set `NO_COLOR=1` to disable colour.

Use `dotnet build path/to/action.cs` to compile an action script locally. See [AGENTS.md](AGENTS.md) for repository conventions and the [ReactiveUI contribution guide](https://www.reactiveui.net/contribute/) for how to contribute.

## Sponsors

Thanks to [JetBrains](https://www.jetbrains.com/community/opensource/), [Anthropic](https://claude.com/contact-sales/claude-for-oss), [OpenAI](https://developers.openai.com/community/codex-for-oss), and [Snyk](https://snyk.io/open-source/) for supporting ReactiveUI.
