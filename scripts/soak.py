"""
Randomised soak test against the mounted drive (spec 25 phase 9, scaled down). Needs Core running with --dev for the network flaps.
Keeps an in-memory model of every file it writes and compares it with the drive and with Drive's own records at the end.

usage: python -u scripts/soak.py <folder on the mounted drive> [minutes=20] [--flaps]
"""
import hashlib, os, random, shutil, sqlite3, subprocess, sys, time, uuid

root = sys.argv[1]; minutes = float(sys.argv[2]) if len(sys.argv) > 2 and not sys.argv[2].startswith("--") else 20.0
flaps = "--flaps" in sys.argv
data = os.path.join(os.environ["LOCALAPPDATA"], "CloudVault"); db = os.path.join(data, "cloudvault.db"); fault = os.path.join(data, "fault.txt")
rnd = random.Random(int(time.time()))
def q(sql, *a):
    c = sqlite3.connect(db, timeout=30)
    try: return c.execute(sql, a).fetchall()
    finally: c.close()
def setfault(m): open(fault, "w").write(m)
def md5b(b): return hashlib.md5(b).hexdigest()
def md5f(p):
    h = hashlib.md5()
    with open(p, "rb") as f:
        for b in iter(lambda: f.read(1 << 20), b""): h.update(b)
    return h.hexdigest()
def core_stats():
    out = subprocess.run(["powershell", "-NoProfile", "-Command", "(Get-Process CloudVault.Core -ErrorAction SilentlyContinue | Select -First 1 | % { [int]($_.WorkingSet64/1MB), [int]$_.CPU }) -join ','"], capture_output=True, text=True).stdout.strip()
    try: mb, cpu = out.split(","); return int(mb), int(cpu)
    except ValueError: return None

base = os.path.join(root, "cv-soak-" + uuid.uuid4().hex[:6]); os.makedirs(base)
files = {}          # relative path -> (md5, size)
dirs = {""}         # relative dirs
first_op = q("select coalesce(max(op_id),0) from operations")[0][0]
counts = dict(create=0, overwrite=0, safesave=0, rename=0, move=0, delete=0, mkdir=0, read=0, listing=0, rmdir=0)
errors = []
journal = []        # (seconds, action, detail) for diagnosing any mismatch
def J(act, *d): journal.append((round(time.time() - start, 1), act, *d))
def abs_(rel): return os.path.join(base, rel) if rel else base
def new_name(): return f"{rnd.choice(['doc','img','clip','notes','data'])}-{rnd.randrange(10**6)}{rnd.choice(['.txt','.bin','.jpg','.docx'])}"
def rand_bytes():
    return rnd.randbytes(rnd.choice([0, 100, 5_000, 80_000, 600_000, 2_500_000, 6_000_000]))
def join(d, n): return os.path.join(d, n) if d else n

start = time.time(); end = start + minutes * 60; next_flap = start + 240; mem = []; flapping = False; flap_until = 0
try:
    while time.time() < end:
        now = time.time()
        if flaps:
            if flapping and now > flap_until: setfault("none"); flapping = False
            if not flapping and now > next_flap:
                mode = rnd.choice(["offline", "429", "500x5"]); setfault(mode); flapping = True; flap_until = now + rnd.uniform(10, 25); next_flap = now + rnd.uniform(200, 320)
                print(f"[{int((now-start)/60)} min] fault {mode} for ~{int(flap_until-now)} s")
        act = rnd.choices(["create", "overwrite", "safesave", "rename", "move", "delete", "mkdir", "read", "listing", "rmdir"], [22, 10, 8, 10, 6, 10, 5, 18, 8, 3])[0]
        try:
            if act == "mkdir":
                d = join(rnd.choice(sorted(dirs)), f"dir{rnd.randrange(10**5)}"); os.makedirs(abs_(d)); dirs.add(d)
            elif act == "create":
                d = rnd.choice(sorted(dirs)); rel = join(d, new_name()); b = rand_bytes()
                if rel in files: continue
                with open(abs_(rel), "wb") as f: f.write(b)
                files[rel] = (md5b(b), len(b)); J('create', rel, len(b))
            elif act == "overwrite" and files:
                rel = rnd.choice(sorted(files)); b = rand_bytes()
                with open(abs_(rel), "wb") as f: f.write(b)
                files[rel] = (md5b(b), len(b)); J('overwrite', rel, len(b))
            elif act == "safesave" and files:
                rel = rnd.choice(sorted(files)); b = rand_bytes(); tmp = abs_(rel) + ".tmp"
                with open(tmp, "wb") as f: f.write(b)
                os.replace(tmp, abs_(rel)); files[rel] = (md5b(b), len(b)); J('safesave', rel, len(b))
            elif act == "rename" and files:
                rel = rnd.choice(sorted(files)); nr = join(os.path.dirname(rel), new_name())
                if nr in files: continue
                os.rename(abs_(rel), abs_(nr)); files[nr] = files.pop(rel); J('rename', rel, nr)
            elif act == "move" and files and len(dirs) > 1:
                rel = rnd.choice(sorted(files)); nd = rnd.choice(sorted(dirs)); nr = join(nd, os.path.basename(rel))
                if nr in files or nd == os.path.dirname(rel): continue
                os.rename(abs_(rel), abs_(nr)); files[nr] = files.pop(rel); J('move', rel, nr)
            elif act == "delete" and files:
                rel = rnd.choice(sorted(files)); os.remove(abs_(rel)); del files[rel]; J('delete', rel)
            elif act == "read" and files:
                rel = rnd.choice(sorted(files)); want = files[rel]
                got = md5f(abs_(rel))
                if got != want[0]: errors.append(f"read mismatch {rel}")
            elif act == "listing":
                d = rnd.choice(sorted(dirs)); want = {os.path.basename(r) for r in files if os.path.dirname(r) == d} | {os.path.basename(x) for x in dirs if x and os.path.dirname(x) == d}
                got = set(os.listdir(abs_(d)))
                if got != want:
                    errors.append(f"listing mismatch in '{d}': extra={sorted(got-want)[:3]} missing={sorted(want-got)[:3]}")
                    J('LISTING', d, sorted(want-got)[:2], sorted(got-want)[:2], time.strftime('%H:%M:%S'))
                    for nm in (sorted(want-got)[:1] + sorted(got-want)[:1]):
                        rows = q("select item_id,parent_item_id,win_name,local_state,trashed,substr(drive_id,1,8),version,size,datetime(updated_at,'unixepoch','localtime') from items where win_name=? order by item_id desc limit 3", nm)
                        for r in rows:
                            ops = q("select op_id,kind,state,last_error from operations where item_id=? order by op_id desc limit 4", r[0])
                            print(f"   [{time.strftime('%H:%M:%S')}] DB item for '{nm}': {r} ops={ops}")
            elif act == "rmdir":
                empty = [d for d in dirs if d and not any(r.startswith(d + os.sep) for r in files) and not any(x.startswith(d + os.sep) for x in dirs)]
                if empty: d = rnd.choice(empty); os.rmdir(abs_(d)); dirs.discard(d)
            else: continue
            counts[act] += 1
        except OSError as e:
            errors.append(f"{act} failed: {e}"); J('ERROR', act, str(e)[:80])
        time.sleep(rnd.uniform(0.05, 0.6))
        if int(now - start) // 120 > len(mem):
            s = core_stats(); mem.append(s); print(f"[{int((now-start)/60)} min] ops={sum(counts.values())} files={len(files)} dirs={len(dirs)} core={s}")
finally:
    setfault("none")

print("workload done; waiting for the queue to drain ...", counts)
t0 = time.time()
while time.time() - t0 < 1500 and q("select count(*) from operations where state not in ('DONE','FAILED','CANCELLED')")[0][0] > 0: time.sleep(3)
time.sleep(10)
bad = len(errors)
for e in errors[:20]: print("FAIL", e)
import re
names = set(re.findall(r"([\w-]+\.(?:txt|bin|jpg|docx))", " ".join(errors[:20])))
if names:
    print("journal for the names involved:")
    for j in journal:
        if any(n in str(j) for n in names): print("   ", j)
for rel, (want, size) in files.items():
    p = abs_(rel)
    if not os.path.exists(p): print("FAIL missing", rel); bad += 1; continue
    if md5f(p) != want: print("FAIL content", rel); bad += 1
    rows = q("select i.md5,i.size,i.local_state from items i where i.win_name=? and i.trashed=0 and i.is_folder=0", os.path.basename(rel))
    match = [r for r in rows if r[0] == want or (size == 0 and r[1] == 0)]
    if not match: print("FAIL Drive has no matching record for", rel, rows[:2]); bad += 1
    elif match[0][2] != "SYNCED": print("FAIL not synced", rel, match[0]); bad += 1
live = q("select count(*) from items where trashed=0 and is_folder=0 and local_state<>'LOCAL_DELETED' and win_name in (%s)" % ",".join("?" * len(files)) , *[os.path.basename(r) for r in files]) if files else [(0,)]
failed = q("select kind,last_error from operations where state='FAILED' and op_id>?", first_op)
if failed: print("FAIL failed operations:", failed[:5]); bad += len(failed)
leftovers = [n for _, _, fs in os.walk(base) for n in fs if n.endswith(".tmp")]
if leftovers: print("FAIL leftover temp files", leftovers[:5]); bad += 1
print("core memory/CPU samples (MB, cpu-seconds):", mem)
print(f"{len(files)} files, {len(dirs)-1} folders, {sum(counts.values())} operations, {bad} problem(s)")
shutil.rmtree(base, ignore_errors=True)
sys.exit(1 if bad else 0)
