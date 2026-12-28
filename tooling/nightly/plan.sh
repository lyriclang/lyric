#!/bin/sh
# What the nightly macOS run has to do, as lines of NAME=value for $GITHUB_OUTPUT. For each of three things —
# the dev channel's newest version, the newest release branch, the stable channel's newest version — the
# commit, and state: todo (to check), green (checked, its archive still to deliver), or none. A commit that
# was checked before left an artifact named mac-green-<commit> or mac-red-<commit>: a red one is not
# checked again until something changes, and so nothing is checked twice. GH_TOKEN and
# GITHUB_REPOSITORY are set; MIRROR is the mirror's address (it may be off: GitHub has the indexes too).
set -eu

here=$(dirname "$0")
marked() { # <kind> <commit>: is there an artifact of it that has not expired
  n=$(gh api "repos/$GITHUB_REPOSITORY/actions/artifacts?name=mac-$1-$2&per_page=1" --jq '[.artifacts[] | select(.expired | not)] | length')
  [ "$n" -gt 0 ]
}
state_of() { # <commit> <delivers: yes|no>
  if marked red "$1"; then echo none
  elif marked green "$1"; then [ "$2" = yes ] && echo green || echo none
  else echo todo
  fi
}

# A channel's newest version, if it has no archive for a Mac yet: its version and the commit it was built from.
lacking() { # <channel> <how to turn the version into a commit>
  dir=$(mktemp -d)
  sh "$here/fetch-index.sh" "$1" "$dir" > /dev/null || { echo "the index of $1 cannot be fetched" >&2; return 1; }
  jq -r 'first(.versions[]) | select(.archives | has("aarch64-macos") | not) | .version' "$dir/$1.json"
}

dev=$(lacking dev || true)
if [ -n "$dev" ]; then
  commit=$(gh api "repos/$GITHUB_REPOSITORY/commits/${dev#*+}" --jq .sha 2> /dev/null || true)
fi
echo "dev_version=$dev"
echo "dev_commit=${commit:-}"
echo "dev_state=$([ -n "${commit:-}" ] && state_of "$commit" yes || echo none)"

stable=$(lacking stable || true)
tag=
if [ -n "$stable" ]; then
  tag=$(gh api "repos/$GITHUB_REPOSITORY/commits/v$stable" --jq .sha 2> /dev/null || true)
fi
echo "stable_version=$stable"
echo "stable_commit=$tag"
echo "stable_state=$([ -n "$tag" ] && state_of "$tag" yes || echo none)"

branch=$(git ls-remote --heads origin 'release/*' | sed -n 's|.*refs/heads/||p' | sort -V | tail -n 1)
rsha=
if [ -n "$branch" ]; then rsha=$(gh api "repos/$GITHUB_REPOSITORY/commits/$branch" --jq .sha); fi
echo "release_branch=$branch"
echo "release_commit=$rsha"
echo "release_state=$([ -n "$rsha" ] && state_of "$rsha" no || echo none)"
