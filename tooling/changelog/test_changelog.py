"""The changelog tool on trees of its own. ChangelogToolTests runs this."""
import os, pathlib, shutil, subprocess, sys, tempfile

TOOL = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'changelog.py')
failures = 0

OLD = """# Changelog

Preface.

---

## Unreleased

### Changed

- **Changed before:** kept
  on two lines.

### Fixed

- **Fixed before:** kept.

---

## v1.0.0 — 2026-01-01

### Fixed

- **Old fix:** released.
"""


def tree(files, changelog=OLD):
    root = pathlib.Path(tempfile.mkdtemp())
    (root / 'CHANGELOG.md').write_bytes(changelog.encode('utf-8'))
    (root / 'changelog.d').mkdir()
    (root / 'changelog.d' / 'README.md').write_bytes(b'# not an entry\n')
    for name, content in files.items():
        (root / 'changelog.d' / name).write_bytes(content if isinstance(content, bytes) else content.encode('utf-8'))
    return root


def run(root, *args):
    return subprocess.run([sys.executable, '-I', TOOL, '--root', str(root), *args], capture_output=True, text=True, encoding='utf-8')


def check(name, ok, detail=''):
    global failures
    print(('ok  ' if ok else 'FAIL') + ' ' + name + ('' if ok else '\n' + str(detail)))
    failures += 0 if ok else 1


def left(root):
    return sorted(p.name for p in (root / 'changelog.d').iterdir())


def text(root):
    return (root / 'CHANGELOG.md').read_bytes().decode('utf-8')


# the order of the kinds, of the files within one, and what stands there already
root = tree({'10.fixed.md': '- ten\n', '9.fixed.md': '\n- nine\n  and more\n\n', 'b.added.md': '- bee\n',
             'a.added.md': '- ay\n', 'x.documentation.md': '- doc\n', 'y.removed.md': '- gone\n'})
r = run(root, 'check')
check('check accepts entries', r.returncode == 0, r.stderr)
r = run(root, 'merge')
check('merge succeeds', r.returncode == 0, r.stderr)
expected = """## Unreleased

### Added

- ay
- bee

### Changed

- **Changed before:** kept
  on two lines.

### Removed

- gone

### Fixed

- **Fixed before:** kept.
- nine
  and more
- ten

### Documentation

- doc

---

## v1.0.0 — 2026-01-01
"""
check('kinds in order, numbers by value, old entries in place', expected in text(root), text(root))
check('the preface and the released section stay', text(root).startswith(OLD.split('## Unreleased')[0]) and text(root).endswith(OLD[OLD.index('## v1.0.0'):]), text(root))
check('the files are gone, the README stays', left(root) == ['README.md'], left(root))
once = text(root)
r = run(root, 'merge')
check('a merge of nothing changes nothing', r.returncode == 0 and text(root) == once, r.stderr)

# a heading written twice takes the entry at its first place; an empty heading gets its blank line
root = tree({'1.fixed.md': '- new\n'}, "# C\n\n## Unreleased\n\n### Fixed\n\n### Added\n\n- a\n\n### Fixed\n\n- z\n")
run(root, 'merge')
check('the first heading of the kind, no rule without a next version',
      text(root) == "# C\n\n## Unreleased\n\n### Fixed\n\n- new\n\n### Added\n\n- a\n\n### Fixed\n\n- z\n", repr(text(root)))

# a release
root = tree({'1.added.md': '- new\n'})
r = run(root, 'release', '1.1.0', '--date', '2026-02-03')
check('release succeeds', r.returncode == 0, r.stderr)
check('an empty Unreleased, then the version with all entries',
      '## Unreleased\n\n---\n\n## v1.1.0 — 2026-02-03\n\n### Added\n\n- new\n\n### Changed\n\n- **Changed before:**' in text(root)
      and '- **Fixed before:** kept.\n\n---\n\n## v1.0.0 — 2026-01-01\n' in text(root), text(root))
check('release deletes the files', left(root) == ['README.md'], left(root))
released = text(root)
r = run(root, 'release', '1.2.0')
check('nothing to release is refused', r.returncode == 1 and 'nothing to release' in r.stderr and text(root) == released, r.stderr)
root = tree({'1.added.md': '- new\n'})
for version, why in (('1.0.0', 'has a section of v1.0.0'), ('1.1', 'no version')):
    r = run(root, 'release', version)
    check(f'refused, nothing written: {version}', r.returncode == 1 and why in r.stderr and text(root) == OLD and '1.added.md' in left(root), r.stderr)
r = run(root, 'release', '1.1.0', '--date', 'today')
check('a bad date is refused', r.returncode == 1 and text(root) == OLD, r.stderr)
# the release after an empty one starts from the files alone
root = tree({}, released)
(root / 'changelog.d' / '2.fixed.md').write_bytes(b'- again\n')
r = run(root, 'release', '1.1.1', '--date', '2026-02-04')
check('a release from files alone',
      r.returncode == 0 and '## Unreleased\n\n---\n\n## v1.1.1 — 2026-02-04\n\n### Fixed\n\n- again\n\n---\n\n## v1.1.0 — 2026-02-03\n' in text(root), r.stderr + text(root))

# what check refuses
for name, content, why in (
        ('1.broken.md', '- x\n', 'the name is not'),
        ('1.fixed.txt', '- x\n', 'the name is not'),
        ('Upper.fixed.md', '- x\n', 'the name is not'),
        ('fixed.md', '- x\n', 'the name is not'),
        ('1.fixed.md', '', 'empty'),
        ('1.fixed.md', ' \n\n', 'empty'),
        ('1.fixed.md', 'x\n', "starts with '- '"),
        ('1.fixed.md', '- x\nmore\n', 'indented by two spaces'),
        ('1.fixed.md', '- x\n\n## v2\n', 'indented by two spaces'),
        ('1.fixed.md', b'- caf\xe9\n', 'not UTF-8'),
        ('1.fixed.md', b'\xef\xbb\xbf- x\n', 'byte order mark'),
        ('1.fixed.md', '- **Old fix:** released.\n', 'a released section')):
    root = tree({name: content})
    r = run(root, 'check')
    check(f'check refuses {name} {content!r}', r.returncode == 1 and why in r.stderr and name in r.stderr, r.stderr)
    r = run(root, 'merge')
    check(f'merge refuses {name} {content!r}', r.returncode == 1 and text(root) == OLD and name in left(root), r.stderr)

root = tree({'1.fixed.md': '- **Fixed before:** kept.\n'})
check('an entry also under Unreleased is no released one', run(root, 'check').returncode == 0)
root = tree({'1.fixed.md': '- x\n'})
r = run(root, 'check', '--released')
check('--released refuses a file', r.returncode == 1 and '1.fixed.md: not merged' in r.stderr, r.stderr)
check('--released accepts none', run(tree({}), 'check', '--released').returncode == 0)
root = tree({})
shutil.rmtree(root / 'changelog.d')
check('no directory is no entry', run(root, 'check').returncode == 0)

# the repository's own files
r = subprocess.run([sys.executable, '-I', TOOL, 'check'], capture_output=True, text=True, encoding='utf-8')
check("this repository's changelog.d", r.returncode == 0, r.stderr)

print(f'failures: {failures}')
sys.exit(1 if failures else 0)
