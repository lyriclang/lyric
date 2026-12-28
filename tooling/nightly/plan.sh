#!/bin/sh
# What the nightly macOS run has to do, as lines of NAME=value for $GITHUB_OUTPUT. A run on main has the
# stable channel's newest version; a run on any other branch (develop's) has the dev channel's newest version and
# the newest release branch. For each: <name>_version, <name>_commit, <name>_state and <name>_forced. The state
# is todo (to check), green (checked, its archive still to deliver), or none. A commit that was checked before
# left an artifact named mac-green-<commit> or mac-red-<commit>, made by this repository's own runs: a red one is
# not checked again until RECHECK is set, and so nothing is checked twice. FORCE_VERSION names a version to
# deliver whatever its check said (by hand only). GH_TOKEN and GITHUB_REPOSITORY are set; MIRROR is the mirror's
# address (it may be off: GitHub has the indexes too).
set -eu

here=$(dirname "$0")
repo=$(gh api "repos/$GITHUB_REPOSITORY" --jq .id)

marked() { # <kind> <commit>: is there an artifact of it, of this repository's, that has not expired
  n=$(gh api "repos/$GITHUB_REPOSITORY/actions/artifacts?name=mac-$1-$2&per_page=100" \
    --jq "[.artifacts[] | select(.expired | not) | select(.workflow_run.head_repository_id == $repo)] | length")
  [ "$n" -gt 0 ]
}
state_of() { # <commit> <delivers: yes|no>
  if marked red "$1"; then [ -n "${RECHECK:-}" ] && echo todo || echo none
  elif marked green "$1"; then [ "$2" = yes ] && echo green || echo none
  else echo todo
  fi
}

# The version of a channel (the newest, or the one asked for) if it has no archive for a Mac yet.
lacking() { # <channel> [version]
  dir=$(mktemp -d)
  sh "$here/fetch-index.sh" "$1" "$dir" > /dev/null || { echo "the index of $1 cannot be fetched" >&2; return 1; }
  jq -r --arg v "${2:-}" 'if $v == "" then first(.versions[]) else (.versions[] | select(.version == $v)) end
    | select(.archives | has("aarch64-macos") | not) | .version' "$dir/$1.json"
}
newest_stable() {
  dir=$(mktemp -d)
  sh "$here/fetch-index.sh" stable "$dir" > /dev/null 2>&1 && jq -r 'first(.versions[]) | .version' "$dir/stable.json"
}

channel_part() { # <channel> <name>
  version=$(lacking "$1" "${FORCE_VERSION:-}" || true)
  if [ -n "${FORCE_VERSION:-}" ] && [ -z "$version" ]; then
    echo "::error::$FORCE_VERSION is not a version of the channel $1 that lacks a Mac archive" >&2
    exit 1
  fi
  commit=
  if [ -n "$version" ]; then
    if [ "$1" = dev ]; then ref=${version#*+}; else ref=v$version; fi
    commit=$(gh api "repos/$GITHUB_REPOSITORY/commits/$ref" --jq .sha 2> /dev/null || true)
  fi
  echo "$2_version=$version"
  echo "$2_commit=$commit"
  if [ -z "$commit" ]; then echo "$2_state=none"
  elif [ -n "${FORCE_VERSION:-}" ]; then echo "$2_state=green"
  else echo "$2_state=$(state_of "$commit" yes)"
  fi
  echo "$2_forced=$([ -n "${FORCE_VERSION:-}" ] && echo true || echo false)"
}

empty() { echo "$1_version="; echo "$1_commit="; echo "$1_state=none"; echo "$1_forced=false"; }

case "${GITHUB_REF:-}" in
  refs/heads/main)
    channel_part stable stable
    empty dev
    echo "release_branch="; echo "release_commit="; echo "release_state=none"
    ;;
  *)
    channel_part dev dev
    empty stable
    # only a branch of a version the stable channel does not have yet: an old one is nobody's release
    stable=$(newest_stable || true)
    branch=
    found=
    if [ -n "$stable" ]; then
      for b in $(git ls-remote --heads origin 'release/*' | sed -n 's|.*refs/heads/||p'); do
        v=${b#release/}
        newer=$(printf '%s\n%s\n' "$stable" "$v" | sort -V | tail -n 1)
        if [ "$v" != "$stable" ] && [ "$newer" = "$v" ]; then found="$found $b"; fi
      done
      branch=$(printf '%s\n' $found | sort -V | tail -n 1)
    fi
    rsha=
    if [ -n "$branch" ]; then rsha=$(gh api "repos/$GITHUB_REPOSITORY/commits/$branch" --jq .sha); fi
    echo "release_branch=$branch"
    echo "release_commit=$rsha"
    echo "release_state=$([ -n "$rsha" ] && state_of "$rsha" no || echo none)"
    ;;
esac
