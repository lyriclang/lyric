#!/usr/bin/env python3
"""Measures `lyric check` and `lyric build` (debug profile) on a small package, on the standard
library and on a large package, cold, warm and after a one-line change in a leaf or in the root
module, and prints one Markdown table.

    python3 bench/incremental/measure.py [--runs 3] [--lyric <exe>] [--only small|std|large]
        [--large <dir> [--large-bin <name>] --large-leaf <path> --large-root <path>]
        [--no-build] [--no-std-edit] [--work <dir>] [--clean] [--json <file>] [--timeout 1800]

Every package is measured in a copy under the work directory; nothing in the original packages or
in the installed toolchain is ever written. See README.md for the definitions of the scenarios."""
import argparse, datetime, json, os, pathlib, platform, re, shutil, statistics, subprocess, sys, tempfile, time

HERE = pathlib.Path(__file__).resolve().parent
ROOT = HERE.parent.parent
PHASES = ['parsing', 'analyzing', 'evaluating', 'lowering', 'emitting', 'compiling', 'linking']
SCENARIOS = ['cold', 'warm', 'leaf', 'root']
ANSI = re.compile(r'\x1b\[[0-9;]*[A-Za-z]')
COPY_IGNORE = shutil.ignore_patterns('out', '.git', 'node_modules')

probe_counter = [0]

def rmtree(path):
    def onerror(func, p, _):
        try:
            os.chmod(p, 0o700)
            func(p)
        except OSError:
            pass
    if pathlib.Path(path).exists():
        shutil.rmtree(path, onerror=onerror)

def tail(text, n=15):
    return '\n'.join(text.rstrip().splitlines()[-n:])

def parse_phases(text):
    """The phase times of the 'Timings' line, in seconds; empty when the tool printed none."""
    found = {}
    for line in ANSI.sub('', text).splitlines():
        m = re.match(r'\s*Timings\s+(.*)$', line)
        if not m: continue
        for name, value, unit in re.findall(r'([a-z]+)\s+([0-9.]+)(ms|s)\b', m.group(1)):
            found[name] = float(value) / (1000.0 if unit == 'ms' else 1.0)
    return found

def run_lyric(exe, args, cwd, timeout, env):
    """One command: wall time of the whole process, exit code (None on a timeout), phase times,
    and the combined output."""
    start = time.perf_counter()
    try:
        r = subprocess.run([exe] + args, cwd=cwd, env=env, capture_output=True, text=True,
                           encoding='utf-8', errors='replace', timeout=timeout)
    except subprocess.TimeoutExpired as e:
        wall = time.perf_counter() - start
        out = ''.join(x.decode('utf-8', 'replace') if isinstance(x, bytes) else (x or '') for x in (e.stdout, e.stderr))
        return {'wall': wall, 'exit': None, 'timeout': True, 'phases': {}, 'output': out}
    wall = time.perf_counter() - start
    out = (r.stdout or '') + (r.stderr or '')
    return {'wall': wall, 'exit': r.returncode, 'timeout': False, 'phases': parse_phases(out), 'output': out}

class Package:
    def __init__(self, key, title, directory, exe, leaf, root, extra_args, src_files):
        self.key, self.title, self.dir, self.exe = key, title, directory, exe
        self.leaf, self.root = leaf, root          # relative paths, or None, or a string starting 'n/a'
        self.extra_args = extra_args
        self.src_files = src_files                  # the .lyr files that count as the package's modules

def edit(path):
    """Appends one private function with a number never used before; returns the original bytes."""
    original = path.read_bytes()
    probe_counter[0] += 1
    path.write_bytes(original + b'\n' + f'fn measureProbe{probe_counter[0]}(): int {{ return {probe_counter[0]}; }}\n'.encode())
    return original

def count(files):
    lines = 0
    for f in files:
        with open(f, 'rb') as h:
            lines += sum(1 for _ in h)
    return len(files), lines

def find_toolchain_dir(lyric_exe, env):
    """The directory that holds the real executable and its stdlib5/, or None."""
    exe = pathlib.Path(shutil.which(lyric_exe) or lyric_exe).resolve()
    if (exe.parent / 'stdlib5').is_dir():
        return exe.parent, exe
    r = subprocess.run([str(exe), 'env'], capture_output=True, text=True, encoding='utf-8', errors='replace', env=env)
    for line in r.stdout.splitlines():
        m = re.match(r'std\s+(\S.*?)\s{2,}\(', line + '  (')
        if m and pathlib.Path(m.group(1)).is_dir():
            d = pathlib.Path(m.group(1)).parent
            if (d / exe.name).exists():
                return d, d / exe.name
    return None

def make_std_copy(work, lyric_exe, env, small_dir, timeout):
    """Copies the toolchain directory into the work directory and checks that the copy runs on its
    own stdlib5/ (a syntax error put into the copy's std/uri.lyr must be reported). Returns
    (exe, stdlib_dir, note); exe is None when the copy cannot be used."""
    found = find_toolchain_dir(lyric_exe, env)
    if not found:
        return None, None, 'no stdlib5/ beside the executable and none named by `lyric env`'
    tdir, texe = found
    target = work / 'toolchain'
    rmtree(target)
    shutil.copytree(tdir, target)
    cexe = str(target / texe.name)
    uri = target / 'stdlib5' / 'std' / 'uri.lyr'
    if not uri.exists():
        return None, None, 'the copied stdlib5 has no std/uri.lyr'
    original = uri.read_bytes()
    try:
        uri.write_bytes(original + b'\nfn ( broken\n')
        r = run_lyric(cexe, ['check'], small_dir, timeout, env)
    finally:
        uri.write_bytes(original)
    if r['exit'] in (0, None) or 'error' not in r['output']:
        return None, None, 'the copied executable did not report a syntax error put into its stdlib5/std/uri.lyr (exit %s)' % r['exit']
    return cexe, target / 'stdlib5', 'the copy reported the syntax error put into its own stdlib5/std/uri.lyr'

def measure_package(pkg, commands, runs, timeout, env, results, failures):
    for command in commands:
        args = [command] + pkg.extra_args
        rewarm = lambda: run_lyric(pkg.exe, args, pkg.dir, timeout, env)
        for scenario in SCENARIOS:
            row = {'package': pkg.key, 'command': command, 'scenario': scenario, 'runs': [], 'note': None}
            results.append(row)
            target = None
            if scenario in ('leaf', 'root'):
                rel = pkg.leaf if scenario == 'leaf' else pkg.root
                if rel is None or rel.startswith('n/a'):
                    row['note'] = rel or 'n/a (not given)'
                    continue
                target = (pkg.dir / rel) if not os.path.isabs(rel) else pathlib.Path(rel)
            original = target.read_bytes() if target else None
            try:
                for _ in range(runs):
                    if scenario == 'cold':
                        rmtree(pkg.dir / 'out')
                    elif target is not None:
                        edit(target)
                    r = run_lyric(pkg.exe, args, pkg.dir, timeout, env)
                    row['runs'].append({k: r[k] for k in ('wall', 'exit', 'timeout', 'phases')})
                    if r['exit'] != 0:
                        record_failure(row, r, failures)
                        break
            finally:
                if target is not None:
                    target.write_bytes(original)
            if target is not None and scenario == 'leaf':
                rewarm()   # leaves the build state matching the reverted file for the next scenario

def record_failure(row, r, failures):
    row.setdefault('failure', {'exit': r['exit'], 'timeout': r['timeout'], 'tail': tail(r['output'])})
    failures.append(row)
    label = 'timeout' if r['timeout'] else 'exit %s' % r['exit']
    print('FAILED %s %s %s (%s):\n%s\n' % (row['package'], row['command'], row['scenario'], label, tail(r['output'])), file=sys.stderr)

def fmt(x):
    return '' if x is None else f'{x:.2f}'

def summarize(row):
    good = [r for r in row['runs'] if r['exit'] == 0]
    if 'failure' in row:
        f = row['failure']
        return 'timeout' if f['timeout'] else 'failed (exit %s)' % f['exit'], None, {}
    if not good:
        return None, None, {}
    walls = [r['wall'] for r in good]
    best = min(good, key=lambda r: r['wall'])
    return min(walls), statistics.median(walls), best['phases']

def table(results, packages_shown):
    head = ['Package', 'Command', 'Scenario', 'wall min', 'wall median'] + PHASES
    lines = ['| ' + ' | '.join(head) + ' |', '|' + '|'.join(['---'] * 3 + ['---:'] * (len(head) - 3)) + '|']
    for row in results:
        if row['note']:
            cells = [row['note']] + [''] * (len(head) - 4)
            lines.append('| ' + ' | '.join([row['package'], row['command'], row['scenario']] + cells) + ' |')
            continue
        mn, med, ph = summarize(row)
        if isinstance(mn, str):
            cells = [mn] + [''] * (len(head) - 4)
        else:
            cells = [fmt(mn), fmt(med)] + [fmt(ph.get(p)) for p in PHASES]
        lines.append('| ' + ' | '.join([row['package'], row['command'], row['scenario']] + cells) + ' |')
    return '\n'.join(lines)

def main():
    ap = argparse.ArgumentParser(description=__doc__.split('\n\n')[0])
    ap.add_argument('--lyric', default='lyric', help='the lyric executable to measure (default: lyric on PATH)')
    ap.add_argument('--runs', type=int, default=3)
    ap.add_argument('--large', help='directory of a large package (skipped when absent)')
    ap.add_argument('--large-bin', help='its [[bin]] to build (passed as --bin)')
    ap.add_argument('--large-leaf', help='path of the large package\'s leaf module, relative to it')
    ap.add_argument('--large-root', help='path of the large package\'s root module, relative to it')
    ap.add_argument('--only', action='append', choices=['small', 'std', 'large'], help='measure only these (repeatable)')
    ap.add_argument('--no-build', action='store_true', help='measure `check` only')
    ap.add_argument('--no-std-edit', action='store_true', help='run std on the installed toolchain; its leaf row is n/a')
    ap.add_argument('--work', help='work directory (default: a fresh one under the temp directory)')
    ap.add_argument('--clean', action='store_true', help='remove the work directory at the end')
    ap.add_argument('--json', help='write all raw numbers to this file')
    ap.add_argument('--timeout', type=float, default=1800, help='seconds per command (default 1800)')
    a = ap.parse_args()

    only = set(a.only or ['small', 'std', 'large'])
    commands = ['check'] if a.no_build else ['check', 'build']
    env = dict(os.environ)
    env['LYRIC_TOOLCHAIN'] = 'local'      # the measured executable runs the command, never an installed one
    env.pop('LYRIC_TOOLCHAIN_FROM', None)
    env['NO_COLOR'] = '1'

    lyric_exe = shutil.which(a.lyric) or a.lyric
    ver = subprocess.run([lyric_exe, '--version'], capture_output=True, text=True, encoding='utf-8', errors='replace', env=env)
    version = (ver.stdout or ver.stderr).strip().splitlines()[0] if (ver.stdout or ver.stderr).strip() else 'unknown'

    work = pathlib.Path(a.work).resolve() if a.work else pathlib.Path(tempfile.mkdtemp(prefix='lyric-measure-'))
    work.mkdir(parents=True, exist_ok=True)
    print(f'work directory: {work}', file=sys.stderr)

    packages, notes = [], []
    small_copy = None
    if 'small' in only or 'std' in only:
        small_copy = work / 'small'
        rmtree(small_copy)
        shutil.copytree(ROOT / 'examples' / 'jsonserver', small_copy, ignore=COPY_IGNORE)
    if 'small' in only:
        files = sorted((small_copy / 'src').rglob('*.lyr'))
        packages.append(Package('small', 'small', small_copy, lyric_exe, 'n/a (one module)', 'src/main.lyr', [], files))

    if 'std' in only:
        std_exe, std_lib, note = lyric_exe, None, None
        if not a.no_std_edit:
            std_exe, std_lib, note = make_std_copy(work, lyric_exe, env, small_copy, a.timeout)
            if std_exe is None:
                notes.append(f'std not editable with this executable: {note}')
                std_exe = lyric_exe
            else:
                notes.append(f'std runs on a copy of the toolchain directory: {note}')
        found = find_toolchain_dir(lyric_exe, env)
        lib_dir = std_lib or (found[0] / 'stdlib5' if found else None)
        if lib_dir is None:
            print('cannot find the standard library next to the executable', file=sys.stderr)
            return 2
        mods = sorted(p.stem for p in (lib_dir / 'std').glob('*.lyr'))
        std_dir = work / 'std' / 'stdall'
        rmtree(std_dir)
        (std_dir / 'src').mkdir(parents=True)
        (std_dir / 'lyric.toml').write_text('[package]\nname = "stdall"\nversion = "0.1.0"\n')
        (std_dir / 'src' / 'main.lyr').write_text(''.join(f'import std.{m};\n' for m in mods) + 'fn main(): void { }\n')
        leaf = str(lib_dir / 'std' / 'uri.lyr') if std_lib is not None else 'n/a (std not editable with this executable)'
        pkg = Package('std', 'std', std_dir, std_exe, leaf, 'src/main.lyr', [], [lib_dir / 'std' / f'{m}.lyr' for m in mods])
        packages.append(pkg)

    if 'large' in only and a.large:
        src = pathlib.Path(a.large).resolve()
        if not src.is_dir():
            print(f'--large: {src} is not a directory', file=sys.stderr)
            return 2
        dst = work / 'large'
        rmtree(dst)
        shutil.copytree(src, dst, ignore=COPY_IGNORE)
        extra = ['--offline'] + (['--bin', a.large_bin] if a.large_bin else [])
        files = sorted((dst / 'src').rglob('*.lyr')) if (dst / 'src').is_dir() else []
        packages.append(Package('large', 'large', dst, lyric_exe, a.large_leaf, a.large_root, extra, files))
    elif a.only and 'large' in a.only:
        print('--only large without --large: nothing to measure', file=sys.stderr)

    results, failures = [], []
    start = time.time()
    for pkg in packages:
        print(f'measuring {pkg.key} ...', file=sys.stderr)
        measure_package(pkg, commands, a.runs, a.timeout, env, results, failures)
    elapsed = time.time() - start

    print(f'{version} | {datetime.date.today().isoformat()} | {platform.system()} {platform.release()} | {os.cpu_count()} cores | runs: {a.runs}')
    print()
    for pkg in packages:
        n, l = count(pkg.src_files)
        what = 'files under the compiler\'s stdlib5/std' if pkg.key == 'std' else 'modules under src/'
        print(f'- {pkg.key}: {n} {what}, {l} lines')
    for n in notes:
        print(f'- note: {n}')
    print()
    print(table(results, packages))
    print()
    print('Legend: times in seconds, whole process; "wall" is min and median over the runs, the phase columns '
          'are those of the minimum run. cold = out/ removed first (the toolchain\'s user-level cache is left as it is); '
          'warm = same command again; leaf = after a one-line change in a module that imports no other module of its package '
          'and that others import; root = after a one-line change in the entry module that nothing imports.')

    if a.json:
        doc = {'version': version, 'date': datetime.datetime.now().isoformat(timespec='seconds'), 'os': platform.platform(),
               'cpu_count': os.cpu_count(), 'runs': a.runs, 'work': str(work), 'notes': notes, 'elapsed_seconds': elapsed,
               'packages': {p.key: dict(zip(('modules', 'lines'), count(p.src_files))) for p in packages},
               'results': results}
        pathlib.Path(a.json).write_text(json.dumps(doc, indent=2))
    if a.clean:
        rmtree(work)
    return 1 if failures else 0

if __name__ == '__main__':
    sys.exit(main())
