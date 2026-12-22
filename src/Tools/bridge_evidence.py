"""Join host sends, guest releases and real Hero HP deltas. Review images separately."""
from pathlib import Path
import collections
import csv
import re
import sys

root = Path(__file__).resolve().parents[2]
lab = root.parent / "Together/QA6/alpha652-guest-isolation/lab/Together/QA6"
skills = ("cc", "blazeArmor", "shockWave", "jump")
for tag in sys.argv[1:]:
    path = lab / ("a652-hh-" + tag)
    print(tag)
    for role in ("host", "guest"):
        log = path / (role + "-core-logs/log_latest.log")
        lines = log.read_text(encoding="utf8", errors="replace").splitlines()
        for pattern in ("(?:host-native|guest-wire)", "actual-execute"):
            counts = collections.Counter(re.findall(pattern + r" Bridge Behemoth #\d+ skill=(?:@oldcc:)?(\w+) ", "\n".join(lines)))
            print(role, pattern, *(f"{s}={counts[s]}" for s in skills))
        print("complete", any("[QA6] Complete" in l for l in lines), "errors",
              sum(any(t in l for t in ("Assertion ", " ERR]", " FTL]", "[FAIL]")) for l in lines))
    hits = collections.Counter()
    out = root / "lab" / tag / "contacts.csv"
    with out.open("w", encoding="utf-8-sig", newline="") as f:
        writer = csv.writer(f)
        writer.writerow(("skill", "time", "tick", "before", "after", "loss", "frame", "delayMs", "frameHP"))
        for line in lines:
            m = re.search(r"\[HH\] contact skill=(\w+) at=(\d+) HP=(\d+)->(\d+)", line)
            if not m:
                continue
            skill, tick, before, after = m.groups()
            loss = int(before) - int(after)
            if loss > 0:
                hits[skill] += 1
            frames = []
            for p in sorted(path.glob(f"barrier-651-guest-hit-{skill}-{tick}*.png")):
                facts = p.with_name(p.stem + "-facts")
                if not facts.exists():
                    continue
                t, _, _, hp = facts.read_text(encoding="utf-8-sig").strip().split("|")
                frames.append((p.name, int(t) - int(tick), hp))
            for frame in frames or [("", "", "")]:
                writer.writerow((skill, line[1:9], tick, before, after, loss, *frame))
    print("guest HP losses", dict(hits))
