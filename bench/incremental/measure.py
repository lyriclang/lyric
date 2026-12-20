#!/usr/bin/env python3
"""Measures `lyric check` and `lyric build` (debug profile) on a small package, on the standard
library and on a large package: cold, warm, and after a one-line change at each of several edit
sites (a module nothing imports, a module nearly everything imports), as a change of a function
body and as a change of the module's visible surface. Prints one Markdown table.

    python3 bench/incremental/measure.py [--runs 3] [--lyric <exe>] [--only small|std|large]
        [--std-top <file>] [--std-base <file>]
        [--large <dir> [--large-bin <name>] --large-site <label>=<relative path> ...]
        [--no-build] [--no-std-edit] [--work <dir>] [--clean] [--json <file>] [--timeout 1800]

Every package is measured in a copy under the work directory; nothing in the original packages or
in the installed toolchain is ever written. See README.md for the scenarios."""
import argparse, datetime, json, os, pathlib, platform, re, shutil, statistics, subprocess, sys, tempfile, time

HERE = pathlib.Path(__file__).resolve().parent
ROOT = HERE.parent.parent
PHASES = ['parsing', 'analyzing', 'evaluating', 'lowering', 'emitting', 'compiling', 'linking']
# what `--timings` lists (spec 14 §1.1); the row of a phase that did not run stays empty
TIMED = ['read', 'parse', 'load', 'resolve', 'macros', 'check', 'comptime', 'lower', 'verify', 'emit', 'cc', 'link']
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
    """The phase times of the last 'Timings' line, in seconds; empty when the tool printed none.
    A package with a build script prints one line for the script and then one for itself."""
    found = {}
    for line in ANSI.sub('', text).splitlines():
        m = re.match(r'\s*Timings\s+(.*)$', line)
        if not m: continue
        found = {}
        for name, value, unit in re.findall(r'([a-z]+)\s+([0-9.]+)(ms|s)\b', m.group(1)):
            found[name] = float(value) / (1000.0 if unit == 'ms' else 1.0)
    return found

def parse_timings(text):
    """The `Timings:` block `--timings` prints, in seconds, with the number of modules checked under
    'checked' and the number of modules listed under nothing; empty when there is none. A package with a
    build script compiles the script first: only the block of the command itself is the last."""
    found = {}
    block = False
    for line in ANSI.sub('', text).splitlines():
        if line.strip() == 'Timings:':
            block, found = True, {}
            continue
        if not block:
            continue
        m = re.match(r'\s+([a-z]+)\s+([0-9.]+)s$', line)
        if m and m.group(1) in TIMED:
            found[m.group(1)] = float(m.group(2))
            continue
        m = re.match(r'\s+modules checked: (\d+)$', line)
        if m:
            found['checked'] = int(m.group(1))
        elif not line.startswith(' '):
            block = False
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
        return {'wall': wall, 'exit': None, 'timeout': True, 'phases': {}, 'timings': {}, 'output': out}
    wall = time.perf_counter() - start
    out = (r.stdout or '') + (r.stderr or '')
    return {'wall': wall, 'exit': r.returncode, 'timeout': False, 'phases': parse_phases(out), 'timings': parse_timings(out), 'output': out}

KINDS = ['body', 'signature']

class Site:
    """An edit site: a label, the file edited (None when it cannot be edited: `note` says why) and
    how many modules import it directly and depend on it through any chain of imports."""
    def __init__(self, label, file, note=None):
        self.label, self.file, self.note = label, file, note
        self.direct = self.transitive = None

class Package:
    def __init__(self, key, directory, exe, sites, extra_args, files, graph):
        self.key, self.dir, self.exe, self.sites = key, directory, exe, sites
        self.extra_args = extra_args
        self.files = files          # the .lyr files that count as the package's modules
        self.graph = graph          # {module name: (file or None, set of imported names)}

IMPORT = re.compile(r'^\s*import\s+([\w.]+)', re.M)

def scan_imports(path):
    return set(IMPORT.findall(path.read_text(encoding='utf-8', errors='replace')))

def module_graph(modules):
    """modules: {name: file}. The imports of each that name another module of the corpus."""
    graph = {}
    for name, f in modules.items():
        graph[name] = (f, {i for i in scan_imports(f) if i in modules and i != name})
    return graph

def package_name(directory):
    m = re.search(r'^\s*name\s*=\s*"([^"]+)"', (directory / 'lyric.toml').read_text(encoding='utf-8'), re.M)
    return m.group(1) if m else directory.name

def package_modules(directory):
    name, src = package_name(directory), directory / 'src'
    mods = {}
    for f in sorted(src.rglob('*.lyr')):
        mods[name + '.' + '.'.join(f.relative_to(src).with_suffix('').parts)] = f
    return mods

def dependents(graph):
    """{module: (direct importers, transitive dependents)}."""
    rev = {m: set() for m in graph}
    for m, (_, imps) in graph.items():
        for i in imps:
            rev[i].add(m)
    out = {}
    for m in graph:
        seen, todo = set(), list(rev[m])
        while todo:
            x = todo.pop()
            if x in seen: continue
            seen.add(x)
            todo.extend(rev[x])
        seen.discard(m)
        out[m] = (len(rev[m]), len(seen))
    return out

def fill_dependents(pkg, names_by_file):
    deps = dependents(pkg.graph)
    for site in pkg.sites:
        if site.file is not None and str(site.file) in names_by_file:
            site.direct, site.transitive = deps[names_by_file[str(site.file)]]

def edit(path, kind):
    """Appends one function with a number never used before (private for 'body', public for
    'signature'); returns the original bytes."""
    original = path.read_bytes()
    probe_counter[0] += 1
    n = probe_counter[0]
    vis = 'pub ' if kind == 'signature' else ''
    path.write_bytes(original + b'\n' + f'{vis}fn measureProbe{n}(): int {{ return {n}; }}\n'.encode())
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

def scenario_list(pkg):
    out = [('cold', None, None), ('warm', None, None)]
    for site in pkg.sites:
        for kind in KINDS:
            out.append((f'edit {site.label} {kind}', site, kind))
    return out

def measure_package(pkg, commands, runs, timeout, env, results, failures, timings=False):
    for command in commands:
        args = [command] + pkg.extra_args + (['--timings'] if timings else [])
        plan = scenario_list(pkg)
        for idx, (name, site, kind) in enumerate(plan):
            row = {'package': pkg.key, 'command': command, 'scenario': name, 'site': site.label if site else None,
                   'file': str(site.file) if site and site.file else None, 'kind': kind,
                   'imported_by': site.direct if site else None, 'transitive': site.transitive if site else None,
                   'runs': [], 'note': None}
            results.append(row)
            if site is not None and site.file is None:
                row['note'] = site.note or 'n/a'
                continue
            target = site.file if site else None
            original = target.read_bytes() if target else None
            try:
                for _ in range(runs):
                    if name == 'cold':
                        rmtree(pkg.dir / 'out')
                    elif target is not None:
                        edit(target, kind)
                    r = run_lyric(pkg.exe, args, pkg.dir, timeout, env)
                    row['runs'].append({k: r[k] for k in ('wall', 'exit', 'timeout', 'phases', 'timings')})
                    if r['exit'] != 0:
                        record_failure(row, r, failures)
                        break
            finally:
                if target is not None:
                    target.write_bytes(original)
            if target is not None and idx < len(plan) - 1:
                run_lyric(pkg.exe, args, pkg.dir, timeout, env)   # builds the reverted file: the next scenario starts warm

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

def table(results, totals):
    head = ['Package', 'Command', 'Scenario', 'imported by', 'depends on it (transitive)', 'wall min', 'wall median'] + PHASES
    lines = ['| ' + ' | '.join(head) + ' |', '|' + '|'.join(['---'] * 3 + ['---:'] * (len(head) - 3)) + '|']
    for row in results:
        total = totals.get(row['package'])
        if row['imported_by'] is not None:
            dep = [str(row['imported_by']), f"{row['transitive']} of {total}"]
        else:
            dep = ['', '']
        mn, med, ph = summarize(row)
        if row['note']:
            cells = [row['note']] + [''] * (len(head) - 6)
        elif isinstance(mn, str):
            cells = [mn] + [''] * (len(head) - 6)
        else:
            cells = [fmt(mn), fmt(med)] + [fmt(ph.get(p)) for p in PHASES]
        lines.append('| ' + ' | '.join([row['package'], row['command'], row['scenario']] + dep + cells) + ' |')
    return '\n'.join(lines)

def timings_table(results):
    """The `--timings` phases of the minimum run of each scenario, in seconds, and the modules checked."""
    head = ['Package', 'Command', 'Scenario', 'wall min'] + TIMED + ['modules checked']
    lines = ['| ' + ' | '.join(head) + ' |', '|' + '|'.join(['---'] * 3 + ['---:'] * (len(head) - 3)) + '|']
    for row in results:
        good = [r for r in row['runs'] if r['exit'] == 0]
        if row['note'] or 'failure' in row or not good:
            continue
        best = min(good, key=lambda r: r['wall'])
        t = best['timings']
        cells = [fmt(best['wall'])] + [fmt(t.get(p)) for p in TIMED] + ['' if 'checked' not in t else str(t['checked'])]
        lines.append('| ' + ' | '.join([row['package'], row['command'], row['scenario']] + cells) + ' |')
    return '\n'.join(lines)

def pick_std_top(lib_dir, mods):
    """The std module that no other std module imports; of several, the one with the most lines."""
    graph = module_graph({f'std.{m}': lib_dir / 'std' / f'{m}.lyr' for m in mods})
    imported = set().union(*(imps for _, imps in graph.values()))
    tops = [n for n in graph if n not in imported]
    return max(tops, key=lambda n: count([graph[n][0]])[1])[len('std.'):] if tops else None

def main():
    ap = argparse.ArgumentParser(description=__doc__.split('\n\n')[0])
    ap.add_argument('--lyric', default='lyric', help='the lyric executable to measure (default: lyric on PATH)')
    ap.add_argument('--runs', type=int, default=3)
    ap.add_argument('--large', help='directory of a large package (skipped when absent)')
    ap.add_argument('--large-bin', help='its [[bin]] to build (passed as --bin)')
    ap.add_argument('--large-site', action='append', default=[], metavar='LABEL=PATH',
                    help='an edit site of the large package: a label and a file relative to the package (repeatable)')
    ap.add_argument('--std-top', help='std module that no other std module imports (file name, e.g. toml.lyr); default: chosen from the import graph')
    ap.add_argument('--std-base', default='core.lyr', help='std module nearly everything imports (default core.lyr)')
    ap.add_argument('--only', action='append', choices=['small', 'std', 'large'], help='measure only these (repeatable)')
    ap.add_argument('--no-build', action='store_true', help='measure `check` only')
    ap.add_argument('--no-std-edit', action='store_true', help='run std on the installed toolchain; its top and base sites are n/a')
    ap.add_argument('--work', help='work directory (default: a fresh one under the temp directory)')
    ap.add_argument('--clean', action='store_true', help='remove the work directory at the end')
    ap.add_argument('--timings', action='store_true', help='run the commands with --timings and print a second table of its phases (needs a lyric that has it)')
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

    def package_from_dir(key, directory, exe, sites, extra):
        mods = package_modules(directory)
        pkg = Package(key, directory, exe, sites, extra, list(mods.values()), module_graph(mods))
        fill_dependents(pkg, {str(f): n for n, f in mods.items()})
        return pkg

    if 'small' in only:
        packages.append(package_from_dir('small', small_copy, lyric_exe, [Site('top', small_copy / 'src' / 'main.lyr')], []))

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
        main_file = std_dir / 'src' / 'main.lyr'
        main_file.write_text(''.join(f'import std.{m};\n' for m in mods) + 'fn main(): void { }\n')
        top = a.std_top[:-4] if a.std_top and a.std_top.endswith('.lyr') else (a.std_top or pick_std_top(lib_dir, mods))
        base = a.std_base[:-4] if a.std_base.endswith('.lyr') else a.std_base
        notes.append(f'std top site: std/{top}.lyr (no other std module imports it); base site: std/{base}.lyr')
        sites = [Site('main', main_file)]
        for label, m in (('top', top), ('base', base)):
            if std_lib is None or m is None or not (lib_dir / 'std' / f'{m}.lyr').exists():
                sites.append(Site(label, None, 'n/a (std not editable with this executable)'))
            else:
                sites.append(Site(label, lib_dir / 'std' / f'{m}.lyr'))
        corpus = {f'std.{m}': lib_dir / 'std' / f'{m}.lyr' for m in mods}
        graph = module_graph(corpus)
        graph['stdall.main'] = (main_file, set(corpus))     # the generated main imports every std module
        pkg = Package('std', std_dir, std_exe, sites, [], [lib_dir / 'std' / f'{m}.lyr' for m in mods], graph)
        names = {str(f): n for n, f in corpus.items()}
        names[str(main_file)] = 'stdall.main'
        fill_dependents(pkg, names)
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
        sites = []
        for spec in a.large_site:
            label, _, rel = spec.partition('=')
            if not rel or not (dst / rel).is_file():
                print(f'--large-site {spec}: expected LABEL=PATH with PATH a file of the package', file=sys.stderr)
                return 2
            sites.append(Site(label, dst / rel))
        if not sites:
            print('--large needs at least one --large-site LABEL=PATH', file=sys.stderr)
            return 2
        if (dst / 'src').is_dir():
            packages.append(package_from_dir('large', dst, lyric_exe, sites, extra))
        else:
            print('--large: the package has no src/', file=sys.stderr)
            return 2
    elif a.only and 'large' in a.only:
        print('--only large without --large: nothing to measure', file=sys.stderr)

    results, failures = [], []
    start = time.time()
    for pkg in packages:
        print(f'measuring {pkg.key} ...', file=sys.stderr)
        measure_package(pkg, commands, a.runs, a.timeout, env, results, failures, a.timings)
    elapsed = time.time() - start

    print(f'{version} | {datetime.date.today().isoformat()} | {platform.system()} {platform.release()} | {os.cpu_count()} cores | runs: {a.runs}')
    print()
    totals = {}
    for pkg in packages:
        n, l = count(pkg.files)
        totals[pkg.key] = len(pkg.graph)
        what = 'files under the compiler\'s stdlib5/std (plus the generated main)' if pkg.key == 'std' else 'modules under src/'
        print(f'- {pkg.key}: {n} {what}, {l} lines')
    for n in notes:
        print(f'- note: {n}')
    print()
    print(table(results, totals))
    print()
    if a.timings:
        print(timings_table(results))
        print()
        print('Phases as `--timings` prints them, seconds, of the minimum run; a phase that did not run is empty '
              '(emit, cc and link only for a build, and cc only where a C unit was stale).')
        print()
    print('Times in seconds, whole process; wall is min and median over the runs, the phase columns are those of '
          'the minimum run. cold = out/ removed first (the toolchain\'s user-level cache is left as it is); warm = same '
          'command again; "edit <site> body" = one private function appended to the site\'s module, "edit <site> signature" = '
          'one public function appended. "imported by" counts the modules that import the site directly, "depends on it" '
          'those that reach it through any chain of imports, of the package\'s total.')
    if 'large' in totals:
        print('For the large package only its own src/ modules are counted: dependencies and the standard library are not.')

    if a.json:
        doc = {'version': version, 'date': datetime.datetime.now().isoformat(timespec='seconds'), 'os': platform.platform(),
               'cpu_count': os.cpu_count(), 'runs': a.runs, 'work': str(work), 'notes': notes, 'elapsed_seconds': elapsed,
               'packages': {p.key: {'modules_total': len(p.graph), 'files': count(p.files)[0], 'lines': count(p.files)[1]} for p in packages},
               'results': results}
        pathlib.Path(a.json).write_text(json.dumps(doc, indent=2))
    if a.clean:
        rmtree(work)
    return 1 if failures else 0

if __name__ == '__main__':
    sys.exit(main())
