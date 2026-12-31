# Judges the jobs of a run attempt when a called workflow reports "abandoned", which GitHub does when no runner took one
# of its jobs. The input is the pages of the attempt's job list, slurped into one array.
#
# The only jobs excused are macOS tries that no runner took, in a called workflow whose "macOS result" job passed.

def tries: "Build and test on macOS" + ("", " (second try)", " (third try)", " (fourth try)");

# The names of the calling jobs, and the job's own name.
def caller: .name | split(" / ") | .[:-1] | join(" / ");
def own: .name | split(" / ") | last;

def untaken:
  .conclusion == "cancelled" and (.runner_name // "") == "" and (.steps // [] | length) == 0
  and caller != "" and (own | IN(tries));

[.[].jobs[]?] as $jobs
| [$jobs[] | select(own == "macOS result" and .conclusion == "success") | caller] as $replaced
| [$jobs[] | select(untaken) | caller] as $retried
# A job still running is this check or one it does not wait for, unless its workflow is one that was retried.
| [$jobs[]
    | select(
        if .status != "completed" then caller | IN($retried[])
        elif .conclusion == "success" or .conclusion == "skipped" then false
        else (untaken and (caller | IN($replaced[]))) | not
        end)
    | .name] as $bad
| "passed=\(($jobs | length) > 0 and ($jobs | length) == .[0].total_count and ($retried | length) > 0 and ($bad | length) == 0)",
  "bad=\($bad | join(", "))"
