#!/bin/sh
# What the nightly run says of a red macOS check: report.sh <title> <commit> <run url> <jobs.json>, where
# jobs.json is the run's jobs as the API gives them. A job that never got a runner, or was cancelled, is
# not red: only a job that ran a step and failed in it is. One issue stands for a branch's red: an open
# issue of the title gets a comment, else one is made. DRY_RUN=1 says what would be done and does it not;
# GH names the command that talks to GitHub (gh), PY the Python (python3).
set -eu

title=$1
commit=$2
url=$3
jobs=$4
gh=${GH:-gh}

red=$(${PY:-python3} -c '
import json, sys
jobs = json.load(open(sys.argv[1]))["jobs"]
for name in sorted({j["name"] for j in jobs if j.get("conclusion") == "failure" and any(s.get("conclusion") == "failure" for s in j.get("steps") or [])}):
    print(name)
' "$jobs")
if [ -z "$red" ]; then
  echo "no job failed in a step: nothing is red (a job without a runner is not)"
  exit 0
fi
body=$(printf 'The macOS check of %s is red.\n\nFailed jobs:\n%s\n\nRun: %s\n' "$commit" "$(printf '%s\n' "$red" | sed 's/^/- /')" "$url")

open=$($gh issue list --state open --search "\"$title\" in:title" --json number,title --jq "[.[] | select(.title == \"$title\")] | .[0].number // empty")
if [ -n "${DRY_RUN:-}" ]; then
  if [ -n "$open" ]; then echo "would comment on issue $open:"; else echo "would open the issue '$title':"; fi
  printf '%s\n' "$body"
  exit 0
fi
if [ -n "$open" ]; then
  $gh issue comment "$open" --body "$body"
else
  $gh issue create --title "$title" --body "$body"
fi
