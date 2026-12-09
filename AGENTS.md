# AGENTS.md

Shared GitHub Actions for every ReactiveUI repository. README.md lists the workflows and actions.

## Rules

- Finish the work. Never use `git stash` to hide it.
- Other repositories pin this one by commit SHA. Workflows here call their own actions with `uses: $/.github/actions/NAME`, never with an `@ref`.
- Nothing runs on macOS unless a project has macOS target frameworks. Analysis (CodeQL, SonarCloud, Snyk) never runs on macOS.
- Skip jobs with `if:`, never with `paths:`. Skip a matrix job's steps, not the job. Guard dependents with `!cancelled()`.
- The build, tests, Codecov, CodeQL and SonarCloud never skip by changed files.
- No NuGet or workload caching. Workload restore stays driven by the solution.

## Verifying

- There is no local way to run a reusable workflow. Push and read the failing log.
- `actionlint .github/workflows/*.yml` lints the workflows.
- `dotnet build path/to/action.cs` compiles a script. Warnings are errors.

## Scripts

- Plain command sequences can be bash. Branching, loops or parsing go in C#, never bash, PowerShell or Python.
- Each script is a `.cs` file-based app next to the `action.yml` that runs it. Workflows never hold scripts.
- Pass inputs through `env:`, then as arguments after `--`. Never put `${{ }}` in script text.
- Secrets stay in the environment. Never pass them as arguments.
- Run from `$RUNNER_TEMP`. Change to `GITHUB_WORKSPACE` inside the script when it needs the checkout.
- Check arguments with a list pattern. On a mismatch, write `::error::` and return 2.
- Write outputs with `File.AppendAllLines` to `GITHUB_OUTPUT` and `GITHUB_ENV`.
- Run `dotnet-environment` before a job's first script.
- On Windows, `shell: bash` is Git Bash. Set `MSYS2_ARG_CONV_EXCL: '*'` for arguments like `/d:x=y`.

## Style

- Comments explain only what the code does not show. Never describe past behaviour.
- Commits use Conventional Commits with one bullet per change.
- Docs are short, plain and describe the repository as it is.
