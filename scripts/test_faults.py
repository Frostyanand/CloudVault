"""
Network/API fault test against the mounted drive (spec 26.3). Needs Core running with --dev (enables the fault hook).
For each scenario: write files, switch a fault on while uploads are in flight, switch it off, wait for the queue to drain,
then compare every file with what Drive recorded (MD5/size from Drive's own response) and check there are no duplicates.

usage: python -u scripts/test_faults.py <folder on the mounted drive, e.g. Y:\\account>
"""
import hashlib, os, random, shutil, sqlite3, sys, time, uuid

root = sys.argv[1]
data = os.path.join(os.environ["LOCALAPPDATA"], "CloudVault"); db = os.path.join(data, "cloudvault.db"); fault = os.path.join(data, "fault.txt")
rnd = random.Random(11)
def q(sql, *a):
    c = sqlite3.connect(db, timeout=30)
    try: return c.execute(sql, a).fetchall()
    finally: c.close()
def setfault(m): open(fault, "w").write(m); time.sleep(1.3)
def drain(limit=600):
    end = time.time() + limit
    while time.time() < end:
        if q("select count(*) from operations where state not in ('DONE','FAILED','CANCELLED')")[0][0] == 0: return True
        time.sleep(2)
    return False
def md5(p):
    h = hashlib.md5()
    with open(p, "rb") as f:
        for b in iter(lambda: f.read(1 << 20), b""): h.update(b)
    return h.hexdigest()

def write_set(d, n, sizes):
    os.makedirs(d, exist_ok=True); out = {}
    for i in range(n):
        b = rnd.randbytes(rnd.choice(sizes)); p = os.path.join(d, f"f{i}.bin")
        with open(p, "wb") as f: f.write(b)
        out[p] = (hashlib.md5(b).hexdigest(), len(b))
    return out

def verify(base, files):
    bad = 0
    for p, (want, size) in files.items():
        rel = os.path.relpath(p, base); parent = os.path.basename(os.path.dirname(p)); name = os.path.basename(p)
        if not os.path.exists(p): print("  FAIL missing", rel); bad += 1; continue
        if md5(p) != want: print("  FAIL content differs", rel); bad += 1
        rows = q("select i.md5,i.size,i.local_state from items i join items pp on pp.item_id=i.parent_item_id join items bb on bb.item_id=pp.parent_item_id where i.win_name=? and pp.win_name=? and bb.win_name=? and i.trashed=0", name, parent, os.path.basename(base))
        if len(rows) != 1: print(f"  FAIL {len(rows)} items for", rel); bad += 1
        elif (rows[0][0], rows[0][1]) != (want, size): print("  FAIL Drive differs", rel, rows[0]); bad += 1
        elif rows[0][2] != "SYNCED": print("  FAIL not synced", rel); bad += 1
    return bad

base = os.path.join(root, "cv-faults-" + uuid.uuid4().hex[:6]); os.makedirs(base)
total_bad = 0
try:
    setfault("none")
    scenarios = [
        ("network down for 25 s during uploads", "offline", 25),
        ("429 rate-limit storm for 30 s", "429", 30),
        ("every 5th request fails with 500 for 40 s", "500x5", 40),
    ]
    for name, mode, secs in scenarios:
        print(f"== {name}")
        files = write_set(os.path.join(base, mode), 6, [30_000, 700_000, 4_000_000, 8_000_000])
        time.sleep(1); setfault(mode)
        t0 = time.time()
        # while the fault is on, the drive must stay usable: listing and reading come from the local index and cache
        slow = 0
        while time.time() - t0 < secs:
            s = time.time(); os.listdir(os.path.join(base, mode)); open(next(iter(files)), "rb").read(100)
            if time.time() - s > 2: slow += 1
            time.sleep(1)
        if slow: print(f"  FAIL drive was slow {slow} times while the fault was on"); total_bad += 1
        pending_during = q("select count(*) from operations where state not in ('DONE','FAILED','CANCELLED')")[0][0]
        setfault("none")
        print(f"  fault off; {pending_during} operations were waiting; draining ...")
        if not drain(): print("  FAIL queue did not drain"); total_bad += 1
        time.sleep(8)
        b = verify(base, files); total_bad += b
        print(f"  {'OK' if not b else 'PROBLEMS'}: {len(files)} files checked")
    failed = q("select kind,last_error from operations where state='FAILED'")
    if failed: print("note: FAILED operations in queue:", failed[:5])
finally:
    setfault("none")
    shutil.rmtree(base, ignore_errors=True)
print("RESULT:", "PASS" if total_bad == 0 else f"{total_bad} problem(s)")
sys.exit(1 if total_bad else 0)
