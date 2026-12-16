# actions-common

Shared GitHub Actions workflows and composite actions for every ReactiveUI repository.

## Calling a workflow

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

Pin a commit SHA on `main`. Renovate updates the pin. Each input has a `description` in its workflow file.
ReactiveUI's [`ci-build.yml`](https://github.com/reactiveui/ReactiveUI/blob/main/.github/workflows/ci-build.yml) is a working example.

## Reusable workflows

| Workflow | What it does |
|---|---|
| `workflow-common-setup-and-build.yml` | Builds and tests on Windows (x64 and Arm64) and Linux, plus macOS for macOS target frameworks. Uploads coverage to Codecov and runs CodeQL, Snyk and SonarCloud. |
| `workflow-common-release.yml` | Picks the release version, builds, packs and signs. |
| `workflow-common-release-unsigned.yml` | Builds and packs without signing. |
| `workflow-common-create-release.yml` | Creates the GitHub release and its tag. |
| `workflow-common-publish-github-packages.yml` | Pushes packages to GitHub Packages. |
| `workflow-common-snyk.yml` | Runs the Snyk scans. |
| `workflow-common-snyk-pr-comment.yml` | Posts one Snyk summary comment on a pull request. |
| `workflow-common-scorecard.yml` | Runs OpenSSF Scorecard. |
| `workflow-common-codeql.yml` | Runs CodeQL on C#, GitHub Actions and optionally JavaScript. |
| `workflow-common-aot-smoke.yml` | Publishes and runs a native AOT test app on Windows and Linux, plus macOS for macOS targets. |
| `workflow-common-benchmarks.yml` | Runs BenchmarkDotNet projects. |
| `workflow-common-benchmarks-ab.yml` | Benchmarks two commits on one runner. |
| `release-train.yml` | Releases several repositories in dependency order. Run it from this repository's Actions tab. |

## Analysis

- C# CodeQL and the reporting job use `analysisRunner`, which defaults to `windows-latest`. The other CodeQL scans use Ubuntu.
- One job merges the platform coverage artifact and runs Codecov, SonarCloud and Snyk. Snyk can reuse the SonarCloud Release build for dependency publication.
- On a Windows reporting runner, the Snyk container scan runs in the existing Ubuntu build. An explicit `SNYK_RUNS_ON` override uses a separate dependency job when its runner differs from `analysisRunner`.
- SonarCloud runs when `SONAR_TOKEN` is passed. Snyk runs when `SNYK_TOKEN` and `SNYK_ORG_ID` are passed.
- SonarCloud imports the merged coverage from the test runs.
- Snyk findings are advisory and skip fork pull requests. Configure the scans with Actions variables: `SNYK_PROJECT_FILE`, `SNYK_TARGET_FRAMEWORK`, `SNYK_CODE_ENABLED`, `SNYK_SECRETS_ENABLED`, `SNYK_IAC_PATH`, `SNYK_CONTAINER_DOCKERFILE`, `SNYK_CONTAINER_CONTEXT`, `SNYK_API` and `SNYK_RUNS_ON`.
- Only default branch runs publish to Snyk, so each repository keeps one set of projects. Pull requests are scanned and commented on, but never published. Those runs build the solution first and publish one dependency project per project file, holding the packages of every target framework. It is sent with the request the Snyk CLI uses, which is not part of Snyk's documented API.

## Composite actions

| Action | What it does |
|---|---|
| `dotnet-environment` | Installs .NET, restores workloads and sets the version. |
| `dotnet-build` | Restores and builds. |
| `dotnet-build-uno` | Builds and packs an Uno solution with MSBuild. |
| `dotnet-test` | Runs tests on Microsoft Testing Platform and uploads coverage. |
| `minver` | Sets the version from git tags. |
| `compute-version-and-tag` | Works out the next release version. |
| `sonarcloud` | Begins and ends a SonarCloud scan. The end step waits for the quality gate, so a failing gate fails the build. |
| `ci-result` | The single check a branch ruleset requires. It fails when any job the workflow waits for failed or was cancelled. |
| `android-emulator-test` | Runs a test project on an Android emulator. Linux x64 only. |
| `apple-simulator-test` | Runs a test project on an iOS or tvOS simulator. macOS only. |
| `certum-sign` | Signs `.nupkg` files with SafeSign and verifies them. |
| `dotnet-benchmarks` | Runs benchmark projects for the A/B workflow. |
| `detect-changes` | Reports code, workflow and macOS changes, and picks the analysis runner. |
| `validate-scripts` | Compiles every action script with warnings as errors. |

## Releases

- `bump`, `preRelease` or `versionOverride` picks the version. The tag is created last, at the built commit.
- A repository with several package families gives each its own `minverTagPrefix`, `tagPrefix` and `artifactSuffix`.
- Signing uses SafeSign with the `CERTUM_USER_ID`, `CERTUM_OTP_URI` and `CERTUM_CERT_FINGERPRINT` secrets.
- The release train reads `build/release-train.json`. Start it with `targets`, then use `dryRun` to check the plan. It needs the `RELEASE_TRAIN_APP_CLIENT_ID` and `RELEASE_TRAIN_APP_PRIVATE_KEY` secrets, and its GitHub App installed on every listed repository.

## WinUI tests

Set `installWindowsAppRuntime: true` to install the Windows App Runtime before the tests.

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
