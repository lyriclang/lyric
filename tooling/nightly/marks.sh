# Sourced by plan.sh: what the marks of a commit say. An artifact mac-green-<commit> or mac-red-<commit>, made by
# this repository's own runs, is left by each check; the newest one counts, so that a commit checked again
# (RECHECK) is what its last check said. Needs gh, GITHUB_REPOSITORY and repo (the repository's id).

marked_at() { # <kind> <commit>: when the newest unexpired artifact of it was made, empty if there is none
  gh api "repos/$GITHUB_REPOSITORY/actions/artifacts?name=mac-$1-$2&per_page=100" \
    --jq "[.artifacts[] | select(.expired | not) | select(.workflow_run.head_repository_id == $repo) | .created_at] | max // empty"
}

state_of() { # <commit> <delivers: yes|no>: todo, green (to deliver) or none
  red=$(marked_at red "$1")
  green=$(marked_at green "$1")
  if [ -z "$red" ] && [ -z "$green" ]; then echo todo
  elif [ -n "$green" ] && { [ -z "$red" ] || [ "$green" \> "$red" ]; }; then [ "$2" = yes ] && echo green || echo none
  else [ -n "${RECHECK:-}" ] && echo todo || echo none
  fi
}
