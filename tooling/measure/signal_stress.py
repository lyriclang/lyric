#!/usr/bin/env python3
"""Can the runtime lose a signal? Runs tests/Lyric5.Tests/programs/shutdown.lyr's binary many times
under load and sends it what SignalTests sends, reading its lines with a blocking poll of this
process's own threads. A line that does not come within the limit is a hang: the program's threads
are printed. The first run of each binary is a control that sends nothing and has to time out."""
import os
import random
import select
import signal
import subprocess
import sys
import threading
import time

LIMIT = 10.0
SENDS = [(None, ["ready"]), (signal.SIGUSR1, ["got User1"]), (signal.SIGUSR1, ["got User1"]),
         (signal.SIGINT, ["interrupted: shutting down", "worker stopped", "done"])]


class Lines:
    def __init__(self, fd):
        self.fd, self.held = fd, b""
        self.poll = select.poll()
        self.poll.register(fd, select.POLLIN)

    def next(self, limit):
        end = time.monotonic() + limit
        while b"\n" not in self.held:
            left = end - time.monotonic()
            if left <= 0 or not self.poll.poll(left * 1000):
                return None
            block = os.read(self.fd, 4096)
            if not block:
                return "<closed>"
            self.held += block
        line, self.held = self.held.split(b"\n", 1)
        return line.decode(errors="replace")


def read(path):
    try:
        with open(path) as f:
            return f.read().strip()
    except OSError as e:
        return "<" + e.strerror + ">"


def state(pid):
    out = [l for l in read(f"/proc/{pid}/status").splitlines()
           if l.startswith(("State", "Threads", "SigPnd", "ShdPnd", "SigBlk", "SigCgt"))]
    for tid in sorted(os.listdir(f"/proc/{pid}/task"), key=int):
        task = f"/proc/{pid}/task/{tid}"
        stat = read(task + "/stat")
        out.append(f"  thread {tid}: state {stat.rsplit(')', 1)[-1].split()[0]} wchan {read(task + '/wchan')} "
                   f"syscall {read(task + '/syscall')[:40]}")
    return "\n".join(out)


def run(binary, limit, silent=False):
    """None where everything came, else what did not; with the longest wait for a line."""
    p = subprocess.Popen([binary], stdout=subprocess.PIPE, stderr=subprocess.PIPE, bufsize=0)
    worst = 0.0
    try:
        lines = Lines(p.stdout.fileno())
        for step, (sent, expected) in enumerate(SENDS):
            if sent is not None and not silent:
                if random.random() < 0.5:
                    time.sleep(random.random() * 0.003)
                os.kill(p.pid, sent)
            for want in expected:
                start = time.monotonic()
                got = lines.next(limit)
                if got != want:
                    report = f"step {step}: wanted {want!r}, got {got!r} after {time.monotonic() - start:.1f} s\n{state(p.pid)}"
                    p.kill()
                    return report + "\n  stderr: " + p.stderr.read().decode(errors="replace"), worst
                if sent is not None:
                    worst = max(worst, time.monotonic() - start)
        code = p.wait(timeout=limit)
        return (None if code == 0 else f"exit code {code}: {p.stderr.read().decode(errors='replace')}"), worst
    except subprocess.TimeoutExpired:
        return "did not end\n" + state(p.pid), worst
    finally:
        if p.poll() is None:
            p.kill()
            p.wait()
        p.stdout.close()
        p.stderr.close()


def main():
    seconds = float(sys.argv[1])
    cores = os.cpu_count()
    burners = [subprocess.Popen([sys.executable, "-I", "-c", "while True: pass"]) for _ in range(cores)]
    failed = 0
    try:
        for binary in sys.argv[2:]:
            report, _ = run(binary, 3.0, silent=True)
            print(f"== {binary}\ncontrol, no signal sent: {report}", flush=True)
            if report is None or not report.startswith("step 1:"):
                print("the control did not time out")
                return 2
            runs, bad, worst, lock = [0], [], [0.0], threading.Lock()
            end = time.monotonic() + seconds

            def work():
                while time.monotonic() < end and len(bad) < 3:
                    report, longest = run(binary, LIMIT)
                    with lock:
                        runs[0] += 1
                        worst[0] = max(worst[0], longest)
                        if report is not None:
                            bad.append(report)

            threads = [threading.Thread(target=work) for _ in range(2 * cores)]
            for t in threads:
                t.start()
            for t in threads:
                t.join()
            for report in bad:
                print("HANG OR FAILURE: " + report)
            print(f"{runs[0]} runs, {len(bad)} failed, longest wait for a line after a signal {worst[0] * 1000:.0f} ms, "
                  f"{cores} cores, {2 * cores} at once, {cores} busy processes beside", flush=True)
            failed += len(bad)
    finally:
        for b in burners:
            b.kill()
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
