#!/usr/bin/env python3
"""The changelog's unreleased entries, one file per change in `changelog.d/`.

    changelog.py check [--released]        the files are what a merge can read
    changelog.py merge                     folds them into CHANGELOG.md's "## Unreleased" and deletes them
    changelog.py release X.Y.Z [--date D]  the same, and "## Unreleased" becomes "## vX.Y.Z — D"

A file is `<name>.<kind>.md`: the name is an issue's or a pull request's number or a few words with
hyphens, the kind one of KINDS. Its content is what CHANGELOG.md gets: one or more `- ` bullets,
their further lines indented.

A merge appends each entry to the first heading of its kind under "## Unreleased", after what stands
there, and writes a heading that is missing. Kinds come in the order of KINDS, the files of a kind by
their name, numbers by value. What CHANGELOG.md holds already is not moved.

`check` also refuses a file whose entry a released section holds: a release deleted such a file, and
a merge of the branch brought it back. With `--released` it refuses any file, as the branch a release
is made on must have none. `--root` names another tree than this repository (the tests).
"""

import argparse
import datetime
import pathlib
import re
import sys

KINDS = {"added": "Added", "changed": "Changed", "removed": "Removed", "fixed": "Fixed", "documentation": "Documentation"}
NAME = re.compile(r"([a-z0-9]+(?:-[a-z0-9]+)*)\.(" + "|".join(KINDS) + r")\.md")
UNRELEASED = "## Unreleased"


class Invalid(Exception):
    pass


def files(root):
    """Every file of changelog.d/ but its README, in the order a merge takes them."""
    directory = root / "changelog.d"
    if not directory.is_dir():
        return []
    def order(path):
        return [(0, int(part), "") if part.isdigit() else (1, 0, part) for part in re.split(r"(\d+)", path.name) if part]
    return sorted((p for p in directory.iterdir() if p.name != "README.md"), key=order)


def read(path):
    """The entry of one file, as lines without surrounding blank lines; Invalid says what is wrong."""
    match = NAME.fullmatch(path.name)
    if not path.is_file() or not match:
        raise Invalid(f"the name is not <name>.<kind>.md with a kind of {', '.join(KINDS)}")
    try:
        text = path.read_bytes().decode("utf-8")
    except UnicodeDecodeError:
        raise Invalid("not UTF-8") from None
    if text.startswith("\ufeff"):
        raise Invalid("starts with a byte order mark")
    lines = [line.rstrip() for line in text.split("\n")]
    while lines and not lines[0]:
        lines.pop(0)
    while lines and not lines[-1]:
        lines.pop()
    if not lines:
        raise Invalid("empty")
    if not lines[0].startswith("- "):
        raise Invalid("the entry starts with '- '")
    for line in lines:
        if line and not line.startswith(("- ", "  ")):
            raise Invalid(f"a line is a bullet ('- ') or indented by two spaces, not: {line[:40]!r}")
    return match.group(2), lines


def sections(root):
    """CHANGELOG.md as the lines before "## Unreleased", its body, and the lines from the next "## "."""
    lines = (root / "CHANGELOG.md").read_bytes().decode("utf-8").split("\n")
    if UNRELEASED not in lines:
        raise Invalid(f"CHANGELOG.md has no line '{UNRELEASED}'")
    start = lines.index(UNRELEASED)
    end = next((i for i in range(start + 1, len(lines)) if lines[i].startswith("## ")), len(lines))
    body = lines[start + 1:end]
    # the rule between two versions is no part of the body: join() writes it again
    while body and body[-1].strip() in ("", "---"):
        body.pop()
    while body and not body[0]:
        body.pop(0)
    return lines[:start], body, lines[end:]


def join(before, body, after):
    out = before + [UNRELEASED, ""]
    if body:
        out += body + [""]
    if after:
        out += ["---", ""] + after
    return "\n".join(out)


def problems(root, released=False):
    """Every complaint about changelog.d/, as "file: what"."""
    found = []
    present = files(root)
    if present and released:
        return [f"changelog.d/{p.name}: not merged into CHANGELOG.md" for p in present]
    old = set()
    if present:
        _, _, after = sections(root)
        old = {line.rstrip() for line in after}
    for path in present:
        try:
            _, lines = read(path)
        except Invalid as reason:
            found.append(f"changelog.d/{path.name}: {reason}")
            continue
        if any(line.startswith("- ") and line in old for line in lines):
            found.append(f"changelog.d/{path.name}: a released section of CHANGELOG.md holds this entry; delete the file")
    return found


def merged(body, entries):
    """The body of "## Unreleased" with the entries, a list of (kind, lines) in merge order."""
    body = list(body)
    order = list(KINDS.values())
    for kind, title in KINDS.items():
        new = [line for k, lines in entries if k == kind for line in lines]
        if not new:
            continue
        heading = f"### {title}"
        if heading in body:
            at = next((i for i in range(body.index(heading) + 1, len(body)) if body[i].startswith("### ")), len(body))
            while body[at - 1] == "":
                at -= 1
            if body[at - 1] == heading:
                new = [""] + new
            body[at:at] = new
            continue
        later = order[order.index(title) + 1:]
        at = next((i for i, line in enumerate(body) if line.startswith("### ") and line[4:] in later), len(body))
        block = [heading, ""] + new
        if at < len(body):
            block.append("")
        elif body:
            block.insert(0, "")
        body[at:at] = block
    return body


def merge(root):
    """Folds changelog.d/ into CHANGELOG.md and deletes the files; returns how many there were."""
    found = problems(root)
    if found:
        raise Invalid("\n".join(found))
    present = files(root)
    if present:
        before, body, after = sections(root)
        write(root, join(before, merged(body, [read(p) for p in present]), after))
        for path in present:
            path.unlink()
    return len(present)


def release(root, version, date):
    if not re.fullmatch(r"\d+\.\d+\.\d+", version):
        raise Invalid(f"'{version}' is no version X.Y.Z")
    datetime.date.fromisoformat(date)
    _, body, after = sections(root)
    if any(line == f"## v{version}" or line.startswith(f"## v{version} ") for line in after):
        raise Invalid(f"CHANGELOG.md has a section of v{version}")
    if not body and not files(root):
        raise Invalid("nothing to release: '## Unreleased' is empty and changelog.d/ holds no file")
    merge(root)
    before, body, after = sections(root)
    section = [f"## v{version} — {date}", ""] + body + [""] + (["---", ""] + after if after else [])
    write(root, join(before, [], section))


def write(root, text):
    (root / "CHANGELOG.md").write_bytes(text.encode("utf-8"))


def main(argv=None):
    ap = argparse.ArgumentParser(description="The changelog's unreleased entries in changelog.d/.")
    ap.add_argument("--root", type=pathlib.Path, default=pathlib.Path(__file__).resolve().parents[2])
    verbs = ap.add_subparsers(dest="verb", required=True)
    verbs.add_parser("check").add_argument("--released", action="store_true", help="no file may be left")
    verbs.add_parser("merge")
    rel = verbs.add_parser("release")
    rel.add_argument("version")
    rel.add_argument("--date", default=datetime.datetime.now(datetime.timezone.utc).date().isoformat())
    args = ap.parse_args(argv)
    # the messages hold dashes, which a console's own encoding may not
    for stream in (sys.stdout, sys.stderr):
        stream.reconfigure(encoding="utf-8")
    try:
        if args.verb == "check":
            found = problems(args.root, args.released)
            if found:
                raise Invalid("\n".join(found))
            print(f"changelog.d: {len(files(args.root))} entries")
        elif args.verb == "merge":
            print(f"merged {merge(args.root)} files into CHANGELOG.md")
        else:
            release(args.root, args.version, args.date)
            print(f"CHANGELOG.md: v{args.version} — {args.date}; its summary is yours to write")
    except (Invalid, ValueError) as reason:
        print(reason, file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
