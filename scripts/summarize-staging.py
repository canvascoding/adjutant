"""Read the sampler's JSON lines from stdin and report observed resource consumption."""
import json
import sys

samples = [json.loads(line) for line in sys.stdin if line.strip()]
valid = [row for row in samples if "instance" in row]
intervals = list(zip(samples, samples[1:]))
continuous = [(a, b) for a,b in intervals if a.get("instance") and a["instance"] == b.get("instance")
              and b["cpuUsec"] >= a["cpuUsec"] and b["timestamp"] > a["timestamp"]]
if not continuous:
    raise SystemExit("Insufficient continuous samples")
times = [b["timestamp"]-a["timestamp"] for a,b in continuous]
cpu = [(b["cpuUsec"]-a["cpuUsec"])/10000/d for (a,b),d in zip(continuous,times)]
host = [100*(1-(b["idleTicks"]-a["idleTicks"])/(b["hostTicks"]-a["hostTicks"]))
        for a,b in intervals if b["hostTicks"]>a["hostTicks"]]
def amount(key):
    return round(sum(max(0,b[key]-a[key]) for a,b in continuous)/1048576,2)
print(json.dumps(dict(samples=len(samples), valid=len(valid), elapsedSeconds=samples[-1]["timestamp"]-samples[0]["timestamp"],
    start=samples[0]["timestamp"], end=samples[-1]["timestamp"], continuousSeconds=sum(times),
    longestGap=max(times), instances=len({r["instance"] for r in valid}),
    nonHealthy=sum(r["health"]!="healthy" for r in valid), restarts=max(r["restarts"] for r in valid),
    oom=max(r["oom"] for r in valid), cpuMean=round(sum(x*y for x,y in zip(cpu,times))/sum(times),3),
    cpuP95=round(sorted(cpu)[int(.95*(len(cpu)-1))],3), cpuMax=round(max(cpu),3),
    memoryPeakMiB=round(max(r["peak"] for r in valid)/1048576,1),
    workingSetMiB=round(valid[-1]["workingSet"]/1048576,1),
    hostCpuMean=round(sum(host)/len(host),2), hostCpuMax=round(max(host),2),
    networkRxMiB=amount("rx"), networkTxMiB=amount("tx"), readMiB=amount("read"), writtenMiB=amount("written"))))
