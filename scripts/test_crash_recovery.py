"""
Crash-recovery fault test (spec 26.3: "taskkill /f Core during each op type").
Writes files to the mounted drive, hard-kills Core at random moments, restarts it, and finally checks that
every file reached Drive intact (MD5 recorded from Drive's own response) with no duplicates and no losses.

usage: python scripts/test_crash_recovery.py <folder on the mounted drive, e.g. Y:\\account\\cv-crash> [rounds]
Only touches the folder it creates (cv-crash-<id>) and trashes it at the end (Drive Trash, never permanent delete).
"""
import hashlib, os, random, shutil, sqlite3, subprocess, sys, time, uuid

root = sys.argv[1]; rounds = int(sys.argv[2]) if len(sys.argv) > 2 else 4
core = os.path.join(os.path.dirname(__file__), "..", "src", "CloudVault.Core", "bin", "Debug", "net10.0-windows", "CloudVault.Core.exe")
core = os.path.abspath(core)
db = os.path.join(os.environ["LOCALAPPDATA"], "CloudVault", "cloudvault.db")
rnd = random.Random(7)

def q(sql, *a):
    c = sqlite3.connect(db, timeout=30)
    try: return c.execute(sql, a).fetchall()
    finally: c.close()

def core_running(): return b"CloudVault.Core.exe" in subprocess.run(["tasklist", "/fi", "imagename eq CloudVault.Core.exe"], capture_output=True).stdout
def kill_core(): subprocess.run(["taskkill", "/f", "/im", "CloudVault.Core.exe"], capture_output=True)
def start_core():
    subprocess.Popen([core, "--background", "--dev", "--no-tray"], creationflags=0x00000008 | 0x08000000, close_fds=True)
    end = time.time() + 60
    while time.time() < end:
        if os.path.isdir(root.split("\\cv-")[0]) and core_running(): return
        time.sleep(0.5)
    raise SystemExit("Core did not come back")
def md5(path):
    h = hashlib.md5()
    with open(path, "rb") as f:
        for b in iter(lambda: f.read(1 << 20), b""): h.update(b)
    return h.hexdigest()

if not core_running(): start_core()
base = os.path.join(root, "cv-crash-" + uuid.uuid4().hex[:6]); os.makedirs(base)
expected = {}       # relative path -> (md5, size)
kills = 0
for r in range(rounds):
    d = os.path.join(base, f"round{r}"); os.makedirs(d, exist_ok=True)
    for i in range(5):
        size = rnd.choice([40_000, 600_000, 3_000_000, 9_000_000])
        data = rnd.randbytes(size); name = f"f{i}.bin"; p = os.path.join(d, name)
        try:
            with open(p, "wb") as f: f.write(data)
            expected[os.path.relpath(p, base)] = (hashlib.md5(data).hexdigest(), size)
        except OSError:
            break                                           # the drive vanished mid-round; Core was killed under us
        if rnd.random() < 0.3:                              # sometimes rewrite (safe-save style) so replaced revisions are exercised
            data2 = rnd.randbytes(size // 2 + 1); tmp = p + ".tmp"
            with open(tmp, "wb") as f: f.write(data2)
            os.replace(tmp, p); expected[os.path.relpath(p, base)] = (hashlib.md5(data2).hexdigest(), len(data2))
    time.sleep(rnd.uniform(0.5, 9.0))                        # let some uploads start, others stay queued
    kill_core(); kills += 1; time.sleep(1.5); start_core()
    print(f"round {r}: killed Core after writing {len(expected)} files so far; restarted")

print("final restart done; waiting for the queue to drain ...")
end = time.time() + 900
while time.time() < end:
    pending = q("select count(*) from operations where state not in ('DONE','FAILED','CANCELLED')")[0][0]
    if pending == 0: break
    time.sleep(3)
else:
    print("FAIL queue did not drain in 15 minutes"); sys.exit(1)
time.sleep(10)

bad = 0
for rel, (want, size) in expected.items():
    p = os.path.join(base, rel)
    if not os.path.exists(p): print("FAIL missing on drive:", rel); bad += 1; continue
    got = md5(p)
    if got != want: print("FAIL content differs:", rel); bad += 1
    parent, name = os.path.dirname(rel), os.path.basename(rel)
    rows = q("select i.md5, i.size, i.local_state from items i join items pp on pp.item_id=i.parent_item_id join items bb on bb.item_id=pp.parent_item_id where i.win_name=? and pp.win_name=? and bb.win_name=? and i.trashed=0", name, os.path.basename(parent), os.path.basename(base))
    rows = [r for r in rows]
    if len(rows) != 1: print(f"FAIL {len(rows)} items named {rel}"); bad += 1
    elif rows[0][0] != want or rows[0][1] != size: print("FAIL Drive metadata differs from what was written:", rel, rows[0]); bad += 1
    elif rows[0][2] != "SYNCED": print("FAIL not synced:", rel, rows[0]); bad += 1
stray = [n for _, _, fs in os.walk(base) for n in fs if n.endswith(".tmp")]
if stray: print("FAIL leftover temp files:", stray); bad += 1
failed_ops = q("select kind, last_error from operations where state='FAILED'")
if failed_ops: print("note: failed operations:", failed_ops[:5])
print(f"{len(expected)} files, {kills} hard kills, {bad} problems")
shutil.rmtree(base, ignore_errors=True)
sys.exit(1 if bad else 0)
