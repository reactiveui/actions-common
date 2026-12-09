# actions-common

Every ReactiveUI repository builds, tests, signs and releases its code the same way. This repository holds the
shared pieces that do that work. Each repository calls them instead of keeping its own copy.

## Table of Contents

- [What this repository gives you](#what-this-repository-gives-you)
- [Calling a workflow](#calling-a-workflow)
- [Every repository uses `@main`](#every-repository-uses-main)
- [Reusable workflows](#reusable-workflows)
- [Snyk and SonarCloud scans](#snyk-and-sonarcloud-scans)
- [Composite actions](#composite-actions)
- [Steps are written in C#](#steps-are-written-in-c)
- [How a version is chosen](#how-a-version-is-chosen)
- [Independent release streams](#independent-release-streams)
- [Package signing](#package-signing)
- [The release train](#the-release-train)
- [How dependencies stay current](#how-dependencies-stay-current)
- [Why there is no dependency cache](#why-there-is-no-dependency-cache)
- [Coverage from three operating systems](#coverage-from-three-operating-systems)
- [WinUI tests](#winui-tests)

## What this repository gives you

- **Reusable workflows.** A [reusable workflow](https://docs.github.com/en/actions/sharing-automations/reusing-workflows)
  is a whole GitHub Actions workflow that another repository runs with `uses:`.
- **Composite actions.** A [composite action](https://docs.github.com/en/actions/sharing-automations/creating-actions/creating-a-composite-action)
  is a group of steps that a workflow runs as one step.

## Calling a workflow

Call a reusable workflow from a job in your own workflow:

```yaml
jobs:
  build:
    permissions:
      contents: read
      actions: write
      pull-requests: write
      security-events: write
    uses: reactiveui/actions-common/.github/workflows/workflow-common-setup-and-build.yml@<sha> # main
    with:
      installWorkloads: true
    secrets:
      CODECOV_TOKEN: ${{ secrets.CODECOV_TOKEN }}
      SNYK_TOKEN: ${{ secrets.SNYK_TOKEN }}
      SNYK_ORG_ID: ${{ secrets.SNYK_ORG_ID }}
      SONAR_TOKEN: ${{ secrets.SONAR_TOKEN }}
```

The build job needs every permission in the example, and nothing more. Each job inside the workflow takes only the
part it uses. `contents: read` checks out the code, `actions: write` deletes the per-OS coverage artifacts,
`pull-requests: write` posts the Snyk comment and `security-events: write` uploads the CodeQL results. Each input
has a `description` in the file.

ReactiveUI's [`ci-build.yml`](https://github.com/reactiveui/ReactiveUI/blob/main/.github/workflows/ci-build.yml)
is a working example.

## Every repository pins a commit on `main`

Repositories call these workflows by the commit SHA of `main`, with `# main` after it. Renovate opens a pull
request in each repository when `main` moves and merges it on its own. A change merged here reaches every
repository once that pull request merges.

This repository has no CI that runs the reusable workflows. The repositories that call them are the test.

## Reusable workflows

| Workflow | What it does |
|---|---|
| `workflow-common-setup-and-build.yml` | The standard CI. Builds and tests on Windows (x64 and Arm64) and Linux, adds macOS when changed projects use Apple targets or packages, uploads coverage to Codecov, and runs CodeQL, Snyk and SonarCloud. |
| `workflow-common-release.yml` | Chooses the release version, builds and packs, then signs the packages with SafeSign. |
| `workflow-common-release-unsigned.yml` | Builds and packs without signing. |
| `workflow-common-create-release.yml` | Creates the GitHub release and its tag, with release notes and the packages attached. |
| `workflow-common-publish-github-packages.yml` | Pushes packages to GitHub Packages. |
| `workflow-common-snyk.yml` | Runs Snyk Open Source, Code, Secrets, IaC and Container scans where configured. |
| `workflow-common-snyk-pr-comment.yml` | Posts or updates one Snyk summary comment on each same-repository pull request. |
| `workflow-common-scorecard.yml` | Runs OpenSSF Scorecard on the default branch, publishes the result and uploads the SARIF report to code scanning. The caller grants `contents: read`, `id-token: write` and `security-events: write`. |
| `workflow-common-codeql.yml` | Runs CodeQL on C#, on the repository's GitHub Actions and, if you ask, on JavaScript. The standard CI calls it. |
| `workflow-common-aot-smoke.yml` | Publishes a native AOT test app on Windows, Linux and macOS and runs it. |
| `workflow-common-benchmarks.yml` | Runs [BenchmarkDotNet](https://github.com/dotnet/BenchmarkDotNet) projects and writes the results to the run summary. |
| `workflow-common-benchmarks-ab.yml` | Benchmarks two commits on one runner and marks each benchmark faster, slower or unresolved. |

The standard CI builds, tests, uploads coverage to Codecov and runs CodeQL on every push and pull request, whatever
the change touched. Codecov and code scanning merge rules wait for a result on every commit, and a skipped job
uploads nothing. Snyk skips a change that only touches `.github`. The AOT workflow skips work a change cannot affect.

## Snyk and SonarCloud scans

The standard CI runs Snyk when the caller passes both `SNYK_TOKEN` and `SNYK_ORG_ID`, and SonarCloud when it passes
`SONAR_TOKEN`. Pass them in the build job, as the example under [Calling a workflow](#calling-a-workflow) shows.

SonarCloud waits for the Windows, Linux and macOS test runs and imports their merged coverage. It runs the tests
itself only when that coverage is missing. The project key defaults to `<owner>_<repository>` and the organization to
the repository owner. Set `sonarProjectKey` and `sonarOrganization` to change them.

Snyk Open Source installs .NET 11 and uses the build's workload setting. It scans detected manifests under the source folder.
To scan one project, set `SNYK_PROJECT_FILE` to its path relative to that folder. To scan a specific target,
set `SNYK_TARGET_FRAMEWORK` to a value such as `net11.0`.

The Snyk job scans the repository and writes a summary in GitHub Actions. Findings and scan errors are advisory.
Same-repository pull requests publish to Snyk under a reference such as `pr-474`. Default-branch runs publish under
the branch name. The token needs permission to create or update Snyk Projects. Code and Secrets reporting also needs
**View Project Ignores**. Use Actions variables to configure the scans:

| Scan | When it runs |
| --- | --- |
| Snyk Code | Scans the repository by default. Set `SNYK_CODE_ENABLED` to `false` if Code is not enabled in your Snyk Organisation. |
| Snyk Secrets | Set `SNYK_SECRETS_ENABLED` to `true` once Secrets is enabled in your Snyk Organisation. |
| Snyk IaC | Runs when the checkout contains Terraform files. Set `SNYK_IAC_PATH` to scan a file or directory such as `infra` or `deploy/kubernetes` instead. |
| Snyk Container | Builds and scans the image from a root `Dockerfile`. Set `SNYK_CONTAINER_DOCKERFILE` for a different Dockerfile or `SNYK_CONTAINER_CONTEXT` for a build context other than the repository root. |

The scans run as three parallel jobs. Snyk Open Source restores the solution on the runner that matches its
target platforms. Snyk Code runs on Ubuntu. Snyk Secrets, IaC and Container share one Ubuntu job, because building a
container image needs Linux.

All Snyk scans skip fork pull requests. Set `SNYK_API` only if your Snyk instance has a different API host.

Each same-repository pull request gets one Snyk summary comment as soon as the scans finish, without waiting for the
build or tests. Each scan has a collapsible section with its status and a findings table. The Secrets section shows only a count.
The comment uses the current pull request commit and updates in place. It does not change Snyk dashboard publishing.

CodeQL, Snyk Open Source and SonarCloud choose one runner by reading the checkout's project and build declarations.
Apple targets use macOS, Windows targets use Windows, and other projects use Ubuntu. Uno and WinUI builds use Windows.
Set `SNYK_RUNS_ON` to choose Snyk's runner yourself.

## Composite actions

| Action | What it does |
|---|---|
| `dotnet-environment` | Installs .NET 11 and any extra SDKs in `dotnet-versions`, adds Windows Defender exclusions, restores workloads and sets the version. Set `stamp-version: 'false'` in a job that has no checkout. |
| `dotnet-build` | Restores and builds with the .NET CLI. |
| `dotnet-build-uno` | Restores, builds and packs an Uno solution with MSBuild. |
| `dotnet-test` | Runs the tests on [Microsoft Testing Platform](https://learn.microsoft.com/en-us/dotnet/core/testing/microsoft-testing-platform-intro) and uploads coverage and diagnostic logs. `test-projects` (`testProjects` on the build workflow) takes globs that narrow the run to matching projects, with `!` lines to exclude. |
| `minver` | Reads the version from git tags and exports it for the build. |
| `compute-version-and-tag` | Works out the next release version from the latest release tag. |
| `sonarcloud` | Starts a SonarCloud scan before the build and finishes it after the tests. The end step maps coverage paths from other runners onto the checkout. It always excludes `**/TestResults/**`, so test run output such as TUnit's HTML report is not analyzed as source. |
| `android-emulator-test` | Boots an Android emulator, runs a test project on it and shuts it down. Linux x64 runners only. |
| `apple-simulator-test` | Boots an iOS or tvOS simulator, runs a test project on it and shuts it down. macOS runners only. |
| `certum-sign` | Signs `.nupkg` files with the SafeSign tool and verifies them. |
| `dotnet-benchmarks` | Checks out a commit and runs benchmark projects for the A/B workflow. |
| `detect-changes` | Reports changes to workflows and code. It can also detect Apple changes or choose a runner for a full scan. |
| `validate-scripts` | Compiles every action script with its shared sources and treats compiler and analyzer warnings as errors. |

## Steps are written in C#

Bash is fine for a sequence of plain commands. A step with branching, loops or parsing runs a C# script. The
script is a `.cs` file next to the `action.yml` that runs it, and the step starts it with `dotnet run --file`:

```yaml
- name: Resolve release tag
  shell: bash
  env:
    VERSION_OVERRIDE: ${{ inputs.version-override }}
    TAG_PREFIX: ${{ inputs.tag-prefix }}
  working-directory: ${{ runner.temp }}
  run: dotnet run --file "$GITHUB_ACTION_PATH/release-tag-resolve.cs" -- "$VERSION_OVERRIDE" "$TAG_PREFIX"
```

A reusable workflow cannot read files in this repository. A workflow that needs logic calls a composite action
instead, for example `uses: $/.github/actions/release-tag-resolve`. The `$/` prefix resolves to this repository
at the commit that is running, with no checkout, so a caller's pin covers the actions too. Besides the
actions above, this repository holds one small action for each such step, such as `release-inputs-validate`,
`github-release-create`, `benchmark-run` and the `release-train-*` actions.

Every script follows these rules:

- **Inputs arrive through `env:`.** The step passes them to the script as arguments. The script text never
  contains `${{ }}`, so a value from a pull request cannot change the script's code.
- **The step runs from `$RUNNER_TEMP`.** `dotnet run` reads `Directory.Build.props` from the
  folder it runs in. The temp folder keeps the calling repository's settings out of the script.
- **The script needs the .NET 11 SDK.** A job runs `dotnet-environment` before its first script.
- **A script declares what it needs at the top.** For example, `#:package Name@Version` adds a package.

The `Validate scripts` workflow builds every script on .NET 11 when C# files, action definitions or build settings
change. It also runs on manual dispatch. Other changes skip the build step and still report a successful check.
The check compiles scripts without running their actions.

To run the same check locally from this repository:

```bash
dotnet run --file .github/actions/validate-scripts/validate-scripts.cs -- build
```

Each action's entry point is `<action-name>.cs`. The check includes its `Program.*.cs` companion files and the
shared GitHub sources when its `action.yml` passes `ActionSharedSources`.

## How a version is chosen

- **Every build gets a version from git tags.** [MinVer](https://github.com/adamralph/minver) reads the latest tag. A build after that tag gets a
  pre-release version.
- **A release picks its version first.** `bump` adds one to the major, minor or patch number of the latest
  release. `preRelease` adds an `alpha`, `beta` or `rc` label with a counter. `versionOverride` sets an exact
  version, for example for a backport.
- **The tag comes last.** `workflow-common-create-release.yml` creates the tag at the commit that was built. A
  build or signing failure leaves no tag behind.

## Independent release streams

Each package family uses its own `minverTagPrefix` in `workflow-common-release.yml` and its own solution filter.
Pass that same prefix as `tagPrefix` to `workflow-common-create-release.yml`. Pass the returned `semver2`, `tag`
and `sourceSha` as `version`, `tag` and `target`. Set `title` to the family name followed by its version.

ReactiveUI.SourceGenerators uses one release workflow for both families. One bump input computes the attribute
generators' version from `v` tags and ReactiveUI.Binding's version from `binding-v` tags. A matrix calls the shared
release workflow with each computed `versionOverride` and the same resolved `sourceRef` commit.

Set a distinct `artifactSuffix`, such as `-binding`, for each release matrix entry. The shared workflow uses it on
both `unsigned-nuget` and `signed-nuget`. Publish the signed artifacts together, then use the same family matrix
to call the create-release workflow. Pass each family's signed artifact name as `artifactName`.

GitReleaseNoteGenerator chooses the most recently published stable release matching `tagPrefix` as the notes
baseline. Notes end at the built `target` commit, and changelog links use the exact new `tag`. If a family has no
published stable release, its notes include all history reachable from the built commit. Commits are selected by
that comparison range, not by package or file path.

Leave `tagPrefix` empty for a repository with one release stream. Its notes use the repository's latest release.
An empty `title` uses the version as the release title.

## Package signing

The release workflow signs NuGet packages with the organisation's Certum SimplySign certificate. The `certum-sign`
action does the work on a standard `ubuntu-latest` runner.

**How it signs.** The action installs the [SafeSign](https://www.nuget.org/packages/SafeSign/) .NET tool with
`dotnet tool install --global`. SafeSign talks to the SimplySign cloud service directly. It needs no desktop app,
virtual display or PKCS #11 library. The action then checks each package with `dotnet nuget verify`.

**Which version.** The `safesign-version` input holds the SafeSign version. Renovate keeps it current.

**Which secrets.** The calling job maps `CERTUM_USER_ID`, `CERTUM_OTP_URI` and `CERTUM_CERT_FINGERPRINT` into its
environment. SafeSign reads them from there.

**Which formats.** The action signs `.nupkg` files only.

## The release train

The release train releases several ReactiveUI repositories in dependency order. Other repositories do not call it.
You start it from this repository's Actions tab with `release-train.yml`.

For example, a Splat release needs ReactiveUI, Akavache and the others to move to the new Splat version and release
too. The train does that work for you:

1. It releases Splat with Splat's own `release.yml`.
2. It waits until NuGet lists every new Splat package.
3. It opens a pull request in each repository that depends on Splat. The pull request updates the package
   versions.
4. It merges the pull request when its checks pass, then releases that repository.
5. It repeats steps 2 to 4 down the dependency graph.

A repository whose latest release already points at the head of its branch has nothing new to ship. The train
reuses that release instead of releasing again.

Only the packages a library ships with decide the order. A repository that uses another repository's packages only
in its tests does not list it in `dependsOn`. Its test pins still move to that repository's latest release.

### The config

`build/release-train.json` lists the repositories. Each entry names a repository and the repositories it
`dependsOn`. The train releases a repository only after everything it depends on has released.

```json
{
  "name": "ReactiveUI",
  "dependsOn": ["Primitives", "splat", "ReactiveUI.Binding.SourceGenerators"],
  "releaseInputs": { "bump": "{bump}", "channel": "{channel}" }
}
```

| Setting | What it does |
|---|---|
| `name` | The repository name. The repository is `<owner>/<name>` unless you set `repository`. |
| `dependsOn` | Repositories that must release first. |
| `releaseInputs` | Inputs for the repository's release workflow. `{bump}` and `{channel}` take the train's values. Leave out `{channel}` when the workflow has no channel input. |
| `releaseWorkflow`, `branch` | The release workflow file and the branch it runs on. The defaults are `release.yml` and `main`. |
| `ignorePackages` | Package IDs the train never updates in this repository. |
| `adminMerge` | Merges the pull request past branch protection. Use it when a ruleset requires a review and lists the App as a bypass actor. |

`groups` names sets of repositories, such as `core`. `timeouts` sets how many minutes the train waits for pull
request checks, the release run and NuGet.

### Starting a train

| Input | What it does |
|---|---|
| `targets` | Repositories or groups to release, separated by commas. `all` releases every repository. |
| `includeDownstream` | Also releases every repository that depends on the targets. |
| `exclude` | Repositories or groups to leave out. |
| `bump`, `channel` | The release level and channel for every repository. |
| `onFailure` | `stop` starts no new level after a failure. `continue` keeps releasing the repositories that do not depend on the failed one. |
| `dryRun` | Shows the plan without releasing anything. |

To release Splat and everything that uses it, set `targets` to `splat` and keep `includeDownstream` on.

A repository with its own preset can call the train as a reusable workflow with fixed inputs.

### How versions are updated

The train reads every `.props`, `.targets` and project file in the repository. It updates a
`PackageVersion` or `PackageReference` that names a package from another repository in the config. When the
version is an MSBuild property such as `$(SplatVersion)`, it updates the property instead.

Each package gets its version from this run's release when the train released it. Otherwise it gets the version
from the repository's latest GitHub release. The train never lowers a version, and it leaves ranges and other
expressions alone.

### When a repository fails

The train stops at the failure and reports it. The run summary lists every repository with its result, version,
pull request, release and each version it changed. It ends with the inputs to resume.

Say ReactiveUI fails to build with the new Splat version:

1. Fix the train's pull request in ReactiveUI and merge it.
2. Start the train again with `targets` set to `ReactiveUI`.

Splat does not release again. ReactiveUI picks up the Splat version that already shipped from Splat's latest
release. The train reuses an open pull request on its `release-train/dependencies` branch, so your fix stays.

### The GitHub App

The train acts as an organisation GitHub App. The built-in `GITHUB_TOKEN` cannot do this work: pull requests it
opens do not start CI, and it cannot start workflows in other repositories.

An App token expires after one hour, and a train waits longer than that. So the scripts sign their own tokens
with the App's private key and replace each token before it expires. Commits and pull requests appear as
`<app-name>[bot]`.

The train reads two organisation secrets, and this repository must have access to both:

| Secret | Value |
|---|---|
| `RELEASE_TRAIN_APP_CLIENT_ID` | The App's client ID. |
| `RELEASE_TRAIN_APP_PRIVATE_KEY` | The whole `.pem` private key file. |

Install the App on every repository in the config. The plan job stops before it releases anything when the App is
missing from a planned repository. Give the App these repository permissions:

| Permission | Why |
|---|---|
| Contents: read and write | Push the update branch and merge the pull request. |
| Pull requests: read and write | Open, comment on and merge the pull request. |
| Actions: read and write | Start the release workflow and follow its run. |
| Checks: read, Commit statuses: read | Read the pull request's check results. |

When a ruleset requires a review, add the App to the ruleset's bypass list and set `adminMerge` for that
repository.

## How dependencies stay current

Renovate opens pull requests for dependency updates. It uses the organisation's
[preset](https://github.com/reactiveui/.github/blob/main/renovate.json), which every ReactiveUI repository shares,
and the rules in `.github/renovate.json`.

- **Docker images and actions from `actions/*`, `github/*` and `microsoft/*` are pinned by digest.** A digest names
  one exact image or commit. Renovate updates the digest on the day a new version appears.
- **Trusted updates merge on their own.** These are minor, patch and digest updates to those actions, and digest
  updates to `mcr.microsoft.com`, `ghcr.io/reactiveui` and `docker/dockerfile` images.
- **`reactiveui/*` actions are pinned to a commit on `main`.** Renovate updates the commit as soon as `main` moves
  and merges the update on its own.
- **The SafeSign version is tracked** through the `# renovate:` comment in the `certum-sign` action.

## Why there is no dependency cache

GitHub keeps a separate cache for each branch, and each repository gets 10 GB. Pull requests filled that space and
pushed out the entries builds needed. On Windows, saving the NuGet cache also took longer than restoring the
packages from scratch. So no workflow here caches NuGet packages or workloads.

## Coverage from three operating systems

Each operating system uploads its coverage as a temporary artifact. The collect job merges the three into one
artifact with [`actions/upload-artifact/merge`](https://github.com/actions/upload-artifact/blob/main/merge/README.md)
and deletes the temporary ones. It then uploads the merged coverage
to Codecov. SonarCloud downloads the same merged artifact and rewrites each runner's file paths to its own checkout,
so its coverage also covers code that only one operating system runs.

## WinUI tests

A WinUI test needs the Windows App Runtime. Workloads do not install it and the runner image does not have it.
Set `installWindowsAppRuntime: true` and the workflow installs it before the tests run. The x64 and Arm64
Windows jobs each install the runtime for their own CPU.

The runtime defaults to the latest stable `Microsoft.WindowsAppSDK` major.minor, which Renovate keeps current.
Set `windowsAppRuntimeVersion` only to pin an older runtime.

## Sponsors

[JetBrains](https://www.jetbrains.com/) gives ReactiveUI's maintainers licences for its tools through its
[open source support programme](https://www.jetbrains.com/community/opensource/).
[Anthropic](https://www.anthropic.com/) supports them with [Claude](https://claude.com/) through
[Claude for Open Source](https://claude.com/contact-sales/claude-for-oss).
[OpenAI](https://openai.com/) supports them with [Codex](https://openai.com/codex/) through
[Codex for Open Source](https://developers.openai.com/community/codex-for-oss).
[Snyk](https://snyk.io/) gives the maintainers access to security tools through its
[Secure Developer Program](https://snyk.io/open-source/).

[![JetBrains](https://raw.githubusercontent.com/reactiveui/website/main/docs/images/sponsors/jetbrains.svg)](https://www.jetbrains.com/)
[![Claude by Anthropic](https://raw.githubusercontent.com/reactiveui/website/main/docs/images/sponsors/claude.svg)](https://claude.com/)
[![OpenAI](https://raw.githubusercontent.com/reactiveui/website/main/docs/images/sponsors/openai.svg)](https://openai.com/codex/)
[![Sponsored by Snyk](https://raw.githubusercontent.com/reactiveui/website/e37a112f97ea2e9ea54b21bb7ed9e56df034d618/docs/images/sponsors/snyk.svg)](https://snyk.io/)

See [our sponsors](https://www.reactiveui.net/sponsors/) for more information.
JetBrains, Claude, Anthropic, OpenAI and Codex names and logos are trademarks of their respective owners.
Snyk and the Snyk logo are trademarks of Snyk Ltd.
