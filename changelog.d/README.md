# Changelog entries not yet released

A pull request with a change a user can see adds a file here instead of editing
[`CHANGELOG.md`](../CHANGELOG.md), so that two pull requests never write the same lines. A release
folds the files into `CHANGELOG.md` and deletes them.

## The name

`<name>.<kind>.md`

- `<name>`: the number of the issue or pull request, or a few words with hyphens. Lowercase letters,
  digits and `-`.
- `<kind>`: the heading the entry goes under.

| Kind | Heading | For |
|---|---|---|
| `added` | Added | something new |
| `changed` | Changed | something that behaves differently |
| `removed` | Removed | something that is gone |
| `fixed` | Fixed | a bug |
| `documentation` | Documentation | the Book and other documentation |

A change with entries of two kinds has two files.

## The content

What `CHANGELOG.md` gets: one or more bullets, their further lines indented by two spaces, written
for someone who uses the toolchain. `861.fixed.md`:

```markdown
- **A type alias works in a pattern:** `C.Red` over `type C = Color;` was refused with
  `LYR-SEM0029`.
```

## Merging

Entries go under the heading of their kind in `## Unreleased`, after what stands there. Kinds come in
the order of the table, the files of a kind by name, numbers by value.

```sh
python3 tooling/changelog/changelog.py check            # what CI runs
python3 tooling/changelog/changelog.py release 5.2.0    # in the release commit
```
