#!/bin/sh
# A channel's index and its signature, from the first source that has both: fetch-index.sh <channel> <directory>.
# The mirror first, then GitHub (the `dev` release for dev, the `channels` release for stable). Says which on
# stdout; exits 1 where none has. The signature is checked by whoever reads the index (tools/Package, lyric).
set -eu

channel=$1
dir=$2
mkdir -p "$dir"
github=https://github.com/lyriclang/lyric/releases/download/$([ "$channel" = dev ] && echo dev || echo channels)
for base in "${MIRROR:-https://dl.lyriclang.de}" "$github"; do
  if curl -fsSL --retry 2 --max-time 30 -o "$dir/$channel.json" "$base/$channel.json" \
    && curl -fsSL --retry 2 --max-time 30 -o "$dir/$channel.json.minisig" "$base/$channel.json.minisig"; then
    echo "$base"
    exit 0
  fi
done
exit 1
