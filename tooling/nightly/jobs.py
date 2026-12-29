"""What a nightly check's jobs say: jobs.py <jobs.json> [<name>], where jobs.json is a run's jobs as the API gives them
(`{"jobs": [...]}`, or one job per line) and <name> keeps those of the check named so ("macOS jobs of <name> / ...").
Prints one line for each job that was red: `failed <job>` where a step failed, `timeout <job>` where a job that ran
steps was cancelled (the time limit, or a hang cut off by it). A job that never got a runner has no steps and is
neither: it says nothing about the commit."""
import json
import sys


def load(path):
    text = open(path, encoding="utf-8").read()
    try:
        return json.loads(text)["jobs"]
    except (ValueError, KeyError, TypeError):
        return [json.loads(line) for line in text.splitlines() if line.strip()]


def red(jobs, name=None):
    for job in sorted(jobs, key=lambda j: j["name"]):
        if name is not None and f"macOS jobs of {name} / " not in job["name"]:
            continue
        steps = job.get("steps") or []
        conclusions = [step.get("conclusion") for step in steps]
        if job.get("conclusion") == "failure" and "failure" in conclusions:
            yield "failed", job["name"]
        elif job.get("conclusion") == "cancelled" and "cancelled" in conclusions:
            yield "timeout", job["name"]


if __name__ == "__main__":
    for kind, job in red(load(sys.argv[1]), sys.argv[2] if len(sys.argv) > 2 else None):
        print(kind, job)
