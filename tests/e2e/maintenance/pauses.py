"""The writes of the bench: pauses.py <writer log> <rows in the table> <scenarios file>.

Fails when a write acknowledged to the client is missing (fewer rows than acknowledgements), or when the
writes stopped for longer than a scenario allows. A line of the scenarios file is
"<label> <start epoch> <end epoch> <longest pause allowed, in seconds>"."""
import datetime
import sys


def at(epoch):
    return f"{datetime.datetime.fromtimestamp(epoch, datetime.timezone.utc):%H:%M:%S.%f}"[:-3]


log, rows, scenarios = sys.argv[1], int(sys.argv[2]), sys.argv[3]
oks, kos, last = [], 0, 0.0
for line in open(log):
    parts = line.split()
    if len(parts) < 2 or parts[1] not in ("ok", "ko"):
        continue
    last = float(parts[0])
    if parts[1] == "ok":
        oks.append(last)
    else:
        kos += 1
print(f"acknowledged={len(oks)} failed_attempts={kos} rows={rows}")
if len(oks) < 100:
    sys.exit("FAIL: the writer barely wrote; the bench measured nothing")

# The last pause runs to the end of the log: writes that never came back are a pause too.
pauses = [(b - a, a, b) for a, b in zip(oks, oks[1:] + [last])]
failures = []
for line in open(scenarios):
    label, start, end, allowed = line.split()
    inside = [p for p in pauses if p[2] >= float(start) and p[1] <= float(end)]
    if not inside:
        failures.append(f"{label}: no write was attempted during it")
        continue
    pause, since, _ = max(inside)
    print(f"{label}: longest pause {pause:.2f} s at {at(since)}, {allowed} s allowed")
    if pause > float(allowed):
        failures.append(f"{label}: writes stopped for {pause:.2f} s, more than the {allowed} s allowed")
if rows < len(oks):
    failures.append(f"{len(oks) - rows} acknowledged writes lost")
if failures:
    sys.exit("FAIL: " + "; ".join(failures))
