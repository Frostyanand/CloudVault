"""
Overwrite-versus-upload race hunt. Writes file A, waits a random time that straddles the 5 s upload debounce, the upload and the cache adoption,
overwrites it with B (or replaces it through a temp file), then reads it back at several delays and compares.
usage: python -u scripts/test_overwrite_race.py <folder on the mounted drive> [rounds=40]
"""
import hashlib, os, random, shutil, sqlite3, sys, time, uuid

root = sys.argv[1]; rounds = int(sys.argv[2]) if len(sys.argv) > 2 else 40
base = os.path.join(root, "cv-race-" + uuid.uuid4().hex[:6]); os.makedirs(base)
rnd = random.Random(int(time.time())); bad = 0
def md5(b): return hashlib.md5(b).hexdigest()
def rd(p):
    with open(p, "rb") as f: return f.read()
sizes = [0, 100, 5_000, 80_000, 600_000, 2_500_000, 6_000_000]
try:
    for i in range(rounds):
        p = os.path.join(base, f"f{i}.bin"); a = rnd.randbytes(rnd.choice(sizes)); b = rnd.randbytes(rnd.choice(sizes))
        mode = rnd.choice(["overwrite", "safesave"])
        with open(p, "wb") as f: f.write(a)
        delay = rnd.choice([0.0, 0.3, 2.0, 4.5, 5.2, 6.0, 7.5, 9.0, 12.0])
        time.sleep(delay)
        if mode == "overwrite":
            with open(p, "wb") as f: f.write(b)
        else:
            with open(p + ".tmp", "wb") as f: f.write(b)
            os.replace(p + ".tmp", p)
        for wait in (0, 1.0, 6.0, 8.0):
            time.sleep(wait)
            got = rd(p)
            if got != b:
                kind = "STALE (old content A)" if got == a else f"WRONG (len {len(got)} vs expected {len(b)})"
                dbp = os.path.join(os.environ["LOCALAPPDATA"], "CloudVault", "cloudvault.db")
                c = sqlite3.connect(dbp, timeout=30)
                row = c.execute("select item_id,size,local_state,version,drive_id is not null,md5 from items where win_name=? order by item_id desc limit 1", (os.path.basename(p),)).fetchone()
                loc = c.execute("select path,dirty,open_handles,last_write from local_files where item_id=?", (row[0],)).fetchall() if row else None
                ops = c.execute("select op_id,kind,state,last_error from operations where item_id=? order by op_id", (row[0],)).fetchall() if row else None
                c.close()
                disk = [os.path.getsize(x[0]) if os.path.exists(x[0]) else None for x in (loc or [])]
                print("   db item:", row, "| local_files:", loc, "disk sizes:", disk, "| ops:", ops)
                print(f"FAIL round {i} {mode} delay={delay}s read after +{wait}s: {kind}; A={len(a)}B B={len(b)}B"); bad += 1; break
        else:
            continue
finally:
    time.sleep(2); shutil.rmtree(base, ignore_errors=True)
print("RESULT:", "PASS" if bad == 0 else f"{bad} problem(s) in {rounds} rounds")
sys.exit(1 if bad else 0)
