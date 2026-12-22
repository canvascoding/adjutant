"""Read-only cgroup v2 sampler for one staging container. Outputs aggregate metrics only."""
import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import time


def docker(*args):
    return subprocess.check_output(["docker", *args], text=True, timeout=8,
                                   stderr=subprocess.DEVNULL).strip()


def fields(file):
    return {k: int(v) for k, v in (line.split() for line in file.read_text().splitlines())}


def sample(image):
    host = list(map(int, Path("/proc/stat").read_text().splitlines()[0].split()[1:9]))
    result = dict(timestamp=time.time(), hostTicks=sum(host), idleTicks=host[3]+host[4],
                  hostLoad1=os.getloadavg()[0], hostLoad5=os.getloadavg()[1],
                  availableKiB=int(re.search(r"MemAvailable:\s+(\d+)", Path("/proc/meminfo").read_text())[1]))
    try:
        container, = docker("ps", "--no-trunc", "--filter", "ancestor="+image, "-q").split()
        pid, health, restarts = docker("inspect", "-f",
            "{{.State.Pid}} {{.State.Health.Status}} {{.RestartCount}}", container).split()
        proc = Path("/proc") / str(int(pid))
        relative = (proc/"cgroup").read_text().strip().split("::", 1)[1]
        if container not in relative:
            raise RuntimeError("unexpected control group")
        group = Path("/sys/fs/cgroup") / relative.lstrip("/")
        io = [dict(pair.split("=") for pair in line.split()[1:])
              for line in (group/"io.stat").read_text().splitlines()]
        net = [line.split(":")[1].split() for line in (proc/"net/dev").read_text().splitlines()
               if ":" in line and line.split(":")[0].strip() != "lo"]
        mem = int((group/"memory.current").read_text())
        result.update(instance=container[:12], health=health, restarts=int(restarts),
                      cpuUsec=fields(group/"cpu.stat")["usage_usec"],
                      workingSet=mem-fields(group/"memory.stat")["inactive_file"],
                      memory=mem, peak=int((group/"memory.peak").read_text()),
                      oom=fields(group/"memory.events")["oom_kill"],
                      rx=sum(int(row[0]) for row in net), tx=sum(int(row[8]) for row in net),
                      read=sum(int(row["rbytes"]) for row in io), written=sum(int(row["wbytes"]) for row in io))
    except (OSError, KeyError, ValueError, RuntimeError, IndexError, subprocess.SubprocessError) as error:
        result.update(error=type(error).__name__)
    return result


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("image")
    parser.add_argument("--once", action="store_true")
    args = parser.parse_args()
    start = time.monotonic()
    for i in range(1 if args.once else 1441):
        time.sleep(max(0, start + i*60 - time.monotonic()))
        print(json.dumps(sample(args.image), separators=(",", ":")), flush=True)
