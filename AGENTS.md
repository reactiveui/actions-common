# AGENTS.md

This file guides coding agents working in this repository.

## Zero Tolerance Policy

- **NEVER abandon work halfway through** - if something gets difficult, push through it
- **NEVER use `git stash`** to hide incomplete work - fix the problem directly
- **NEVER give up because a task is complex** - break it down and keep going
- If a tool call is rejected, adapt your approach immediately and continue

## What This Repository Is

This repository holds the GitHub Actions every ReactiveUI repository shares: reusable workflows and composite
actions. README.md describes each one.

**CRITICAL:** Every repository calls this one by a commit SHA on `main`. Renovate moves each repository to the new
commit and merges the update on its own. A change pushed to `main` reaches every repository once that update
merges. Inside this repository, workflows call its own actions at `@main`.

## Verifying a Change

**CRITICAL:** There is no local way to run a reusable workflow. Push the change and let CI decide. Read the
failing log before proposing a cause.

- `actionlint .github/workflows/*.yml` lints the workflows. It does not read the composite actions in
  `.github/actions/`.
- Compile scripts in place with `dotnet build path/to/action.cs`. `Directory.Build.props` applies the
  StyleSharp, PerformanceSharp and SecuritySharp analyzers and treats warnings as errors.
- All actions use file-based apps. Their `action.yml` passes any shared source paths as MSBuild properties to `dotnet run --file`.
- The reusable workflows only run from a calling repository. Check a change there.

## C# Scripts

Bash is fine for a sequence of plain commands such as `dotnet restore` or `apt-get install`. A step with
branching, loops or parsing runs C#. Do not write that logic in bash, PowerShell or Python.

Each script lives in a `.cs` file next to the `action.yml` that runs it. A workflow never holds a script. When a
workflow needs logic, put it in a composite action here and call it with
`uses: $/.github/actions/NAME`. The `$/` prefix resolves to this repository at the commit that is running, so a
caller that pins a workflow to a commit also gets the actions from that commit. Never add an `@ref` to a `$/` path.

### The Shape Every Script Follows

`action.yml`:

```yaml
- name: Resolve release tag
  shell: bash
  env:
    VERSION_OVERRIDE: ${{ inputs.version-override }}
    TAG_PREFIX: ${{ inputs.tag-prefix }}
  working-directory: ${{ runner.temp }}
  run: dotnet run --file "$GITHUB_ACTION_PATH/release-tag-resolve.cs" -- "$VERSION_OVERRIDE" "$TAG_PREFIX"
```

`release-tag-resolve.cs`:

```csharp
using System.Diagnostics;
using static System.Environment;

if (args is not [var versionOverride, var tagPrefix])
{
    Console.WriteLine("::error::Expected the version override and tag prefix arguments.");
    return 2;
}

Directory.SetCurrentDirectory(GetEnvironmentVariable("GITHUB_WORKSPACE")!);

// ...

File.AppendAllLines(GetEnvironmentVariable("GITHUB_OUTPUT")!, [$"tag={tagPrefix}{versionOverride}"]);
return 0;
```

- **Inputs go through `env:`, then arguments.** Never put `${{ }}` inside the script text. A value from a pull
  request or a fork's branch name would become code.
- **Secrets stay in the environment.** Read them with `GetEnvironmentVariable`. Arguments show up in the process
  list.
- **Run from `$RUNNER_TEMP`.** `dotnet run` reads `Directory.Build.props` and analyzers from the
  current folder and its parents. Change to `GITHUB_WORKSPACE` inside the script when it needs the checkout.
- **Check the argument count with a list pattern.** Report a mismatch with `::error::` and return 2.
- **Return the exit code** of anything that fails. Report errors as `::error::` lines.
- **Write outputs and environment** with `File.AppendAllLines` to `GITHUB_OUTPUT` and `GITHUB_ENV`.
- **Set up .NET 11 first.** A job runs `dotnet-environment` before its first script. Pass `stamp-version: 'false'`
  when the job has no checkout or stamps the version later.

### .NET 11 Process APIs

Scripts drive processes with the
[.NET 11 process APIs](https://devblogs.microsoft.com/dotnet/process-api-improvements-in-dotnet-11/). This is how they
behave on the .NET 11 SDK:

| API | Behaviour |
|---|---|
| `Process.Run(fileName, arguments, silent, timeout)` | Returns `ProcessExitStatus` with `ExitCode`, `Canceled` and `Signal`. The child shares the console. |
| `Process.Run(..., silent: true)` | Discards the child's output. |
| `Process.Run(..., timeout: ...)` | Kills the child when the time runs out: `Canceled` is `true`, `ExitCode` is 137 and `Signal` is `SIGKILL`. It does not throw. |
| `Process.RunAndCaptureText(fileName, arguments)` | Returns `ProcessTextOutput` with `StandardOutput`, `StandardError`, `ExitStatus` and `ProcessId`. |
| `Process.RunAndCaptureText(ProcessStartInfo)` | Throws `InvalidOperationException` unless `RedirectStandardOutput` and `RedirectStandardError` are both `true`. |
| `Process.StartAndForget(ProcessStartInfo)` | With `StartDetached = true`, the child keeps running after the script exits. Give it `File.OpenHandle(...)` for `StandardOutputHandle` and `StandardErrorHandle` to keep its log. |
| `File.OpenNullHandle()` | Returns a handle that discards whatever a child writes to it. |

**A bare file name resolves in the host's folder before `PATH`.** A script that `dotnet` started, and that runs
`dotnet`, gets that same `dotnet`. A fake `dotnet` placed first on `PATH` only takes effect when the script runs
through its own apphost.

### `dotnet run -` and File-Based Apps

- **Arguments follow `--`.** An empty string arrives as an empty argument, except under the CodeQL build tracer on
  Windows, which rewrites the `dotnet` command line and can drop it. A script that runs after `codeql-action/init`
  reads its inputs from the environment variables its step sets, as `dotnet-build` does.
- **Directives go at the top of the script:** `#:package Name@Version`, `#:property Key=Value` and `#:sdk`.
  Shared source paths belong in `action.yml`, passed through MSBuild properties. A property name cannot contain `:`.
- **Native AOT is on by default.** Add `#:property PublishAot=false` when a package relies on reflection.
- **Windows-only APIs need a Windows target framework:** `#:property TargetFramework=net11.0-windows10.0.19041.0`.
- **The SDK caches each build** by source text, directives, SDK version and nearby build files. Two copies of the
  same script running at once compete for that cache.
- **The .NET 11 SDK starts an MSBuild server by default.** Set `DOTNET_CLI_USE_MSBUILD_SERVER=0` where a lingering
  server would get in the way, as the benchmarks workflow does.
- Microsoft's reference: [File-based apps](https://learn.microsoft.com/en-us/dotnet/core/sdk/file-based-apps)

### C# Style in Scripts

Use the newest C# the .NET 11 SDK accepts:

- **List patterns** for arguments: `if (args is not [var bump, var tagPrefix])`.
- **Property patterns** for results: `if (Process.Run("pip", ["install", "codecov-cli"]) is { ExitCode: not 0 } install)`.
- **Constant patterns** for strings: `if (preReleaseId is "")`, `pushTag is "true"`.
- **Collection expressions** with spreads, and `with(...)` to pass a capacity or comparer:
  `Dictionary<string, int> geometry = [with(StringComparer.Ordinal)];`.
- **Extension blocks** for small helpers:
  ```csharp
  internal static class ProcessOutputExtensions
  {
      extension(ProcessTextOutput output)
      {
          public string[] Lines => output.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
      }
  }
  ```
- **`params IEnumerable<string>`** for a helper that forwards arguments to a process.
- **Allman braces**, four-space indents, explicit `StringComparison` and `CultureInfo.InvariantCulture`.
- **`using static System.Environment;`** for `GetEnvironmentVariable`.

### Windows Runners

- `shell: bash` on Windows is Git Bash. It rewrites arguments that look like paths, so `/d:sonar.x=y` loses its
  slash. A step that passes such arguments sets `MSYS2_ARG_CONV_EXCL: '*'`.

## Package Signing

- **`certum-sign` installs the SafeSign .NET tool** and signs `.nupkg` files through the SimplySign cloud service. It
  runs on a standard `ubuntu-latest` runner. There is no signer image.
- **The tool version is the `safesign-version` input.** Its `# renovate:` comment keeps it current. Do not remove
  the comment.
- **The sign job runs `dotnet-environment` first.** The tool needs the .NET 10 or 11 runtime.
- **SafeSign reads the credentials from the environment.** The names are `CERTUM_USER_ID`, `CERTUM_OTP_URI` and
  `CERTUM_CERT_FINGERPRINT`. Do not pass them as arguments.
- **Only NuGet packages are signed.** Add other formats when a repository needs them.

## The Release Train

- `release-train.yml` and `release-train-level.yml` run in this repository only. Other repositories do not call them.
- `build/release-train.json` holds the repositories and their `dependsOn` order. Add a repository there, not in
  the workflow.
- **Each level is its own job.** `release-train.yml` has jobs `level-0` to `level-9`, which gives each level its own
  six-hour job limit. The plan fails when the config needs more levels. Add a job and a `levelN` output to raise it.
- **Every job records a result, even when it fails.** Later levels read the `train-result-*` artifacts to find the
  versions to use and to block repositories whose dependency failed.
- **Check a change with `dryRun`.** A dry run plans the train and releases nothing.

## Renovate

- `.github/renovate.json` extends the organisation's
  [preset](https://github.com/reactiveui/.github/blob/main/renovate.json). Rules here apply after the organisation's.
- The preset pins Docker images and `actions/*`, `github/*` and `microsoft/*` actions by digest with no release
  delay. It merges minor, patch and digest updates to those actions, and digest updates to `mcr.microsoft.com`,
  `ghcr.io/reactiveui` and `docker/dockerfile` images, automatically. Change those rules in the preset, not here.
- Other repositories pin `reactiveui/*` actions by commit SHA with a `# main` comment. Renovate updates the SHA
  with no release delay and merges it on its own.
- This repository's calls to its own actions stay on `@main`. `.github/renovate.json` turns Renovate off for them.
  A pin here would point at an older commit of the same repository, and each merged repin would start the next.
- A Dockerfile `ARG` with a `# renovate: datasource=... depName=...` comment on the line above is tracked.

## Skipping Jobs by Changed Files

- The build and AOT workflows start with a `changes` job that runs `detect-changes`.
- **The build, tests, Codecov, CodeQL and SonarCloud never skip by changed files.** Codecov and code scanning merge
  rules wait for a result on every commit. A skipped job uploads nothing and blocks the merge.
- Snyk and the AOT workflow skip a push or pull request that only changes `.github`. The build uses `detect-changes`
  to add macOS when changed projects have macOS target frameworks. Analysis never runs on macOS.
- **Skip with `if:`, never with `paths:` filters.** Repositories require these checks. A skipped job passes a
  required check, and a workflow that never starts leaves the check waiting.
- **A matrix job skips its steps, not the job.** A skipped matrix job reports one check without the matrix values,
  so `build-unix (ubuntu-latest)` would never report.
- **Guard dependents with `!cancelled()`.** The `changes` job skips on events other than push and pull request,
  and a skipped dependency skips every job after it unless the condition says otherwise.

## Decisions Already Made

- **No NuGet or workload caching.** Per-branch caches filled the 10 GB repository budget and evicted each other.
  On Windows, saving the package cache took longer than a cold restore.
- **Workload restore stays driven by the solution.** An explicit workload list goes stale whenever a repository
  adds a target framework.
- **Coverage artifacts are merged with
  [`actions/upload-artifact/merge`](https://github.com/actions/upload-artifact/blob/main/merge/README.md).** Do not search the repository's artifact
  list; a large repository holds over 100,000 artifacts.

## Conventions

### Comments

- A YAML or Dockerfile comment explains something that is not obvious from the code.
- Do not describe what a step used to do, or which approaches were tried.
- A step's `name:` and an input's `description:` already explain it. Do not repeat them in a comment.

### Commits

- Use Conventional Commits: `ci(scope): subject`, `fix(scope): subject`, `build(scope): subject`.
- Give each change one bullet in the body.

## Writing Docs

These rules cover README.md, AGENTS.md and every other doc in the repository.

### Who you write for

Write for a reader at a grade 8 level who knows GitHub Actions basics. They know what a workflow, a job and a
step are. They do not know this repository.

### Sentences

- Put the main point first.
- Give each sentence one subject. Use two only when they are tightly coupled.
- Keep sentences short. Split a sentence that needs a dash, a semicolon or a "which" to hold together.
- Use the active voice. Say who does what: "the workflow signs the packages", not "the packages are signed".
- Use verbs, not nouns made from verbs. Write "decide", not "make a decision".
- Say what is true. Avoid double negatives.
- Cut words that add nothing. Do not restate a point in the next sentence.

### Words

- Use everyday words. When you need a technical term, define it the first time you use it.
- Define each term once. After that, use it without explaining it again.
- Use the same word for the same thing every time. Do not swap in a synonym for variety.
- Use "you" for the reader.

### Structure

- Use headings so a reader can find a topic.
- Use a list for steps or for separate items. Use a table to compare items across the same columns.
- Show a short code example when it explains faster than words.

### Scope

- Describe the repository as it is. Do not describe what it used to do.
