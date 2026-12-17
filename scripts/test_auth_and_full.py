"""
Revoked-sign-in and account-full fault tests (spec 8, 18). Needs Core running with --dev. Uses the fault hook, so Google is never actually revoked.
usage: python -u scripts/test_auth_and_full.py <folder on the mounted drive>
After the revoked scenario the script restores the account state in the database the way a real sign-in would, then restarts Core.
"""
import hashlib, os, random, shutil, sqlite3, subprocess, sys, time, uuid

root = sys.argv[1]
data = os.path.join(os.environ["LOCALAPPDATA"], "CloudVault"); db = os.path.join(data, "cloudvault.db"); fault = os.path.join(data, "fault.txt")
core = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", "src", "CloudVault.Core", "bin", "Debug", "net10.0-windows", "CloudVault.Core.exe"))
rnd = random.Random(5); bad = 0
def q(sql, *a, write=False):
    c = sqlite3.connect(db, timeout=30)
    try:
        r = c.execute(sql, a).fetchall()
        if write: c.commit()
        return r
    finally: c.close()
def setfault(m): open(fault, "w").write(m); time.sleep(1.3)
def check(ok, msg):
    global bad
    print(("  ok   " if ok else "  FAIL ") + msg)
    if not ok: bad += 1
def wait(cond, secs):
    end = time.time() + secs
    while time.time() < end:
        if cond(): return True
        time.sleep(2)
    return False
def running(): return b"CloudVault.Core.exe" in subprocess.run(["tasklist", "/fi", "imagename eq CloudVault.Core.exe"], capture_output=True).stdout
def restart_core():
    subprocess.run(["taskkill", "/f", "/im", "CloudVault.Core.exe"], capture_output=True); time.sleep(2)
    subprocess.Popen([core, "--background", "--dev", "--no-tray"], creationflags=0x00000008 | 0x08000000, close_fds=True)
    wait(lambda: os.path.isdir(os.path.dirname(base)) and running(), 60); time.sleep(5)
def md5(b): return hashlib.md5(b).hexdigest()
def acct_state(): return q("select state from accounts limit 1")[0][0]
def idle(): return q("select count(*) from operations where state not in ('DONE','FAILED','CANCELLED')")[0][0] == 0
def synced(name, want):
    r = q("select md5,local_state from items where win_name=? and trashed=0 order by item_id desc limit 1", name)
    return bool(r) and r[0][0] == want and r[0][1] == "SYNCED"

first_op = q("select coalesce(max(op_id),0) from operations")[0][0]
base = os.path.join(root, "cv-auth-" + uuid.uuid4().hex[:6]); os.makedirs(base)
try:
    setfault("none")
    a = rnd.randbytes(3_000_000); open(os.path.join(base, "before.bin"), "wb").write(a)
    check(wait(lambda: synced("before.bin", md5(a)), 120), "baseline file uploaded")

    print("== sign-in revoked")
    setfault("revoked")
    b = rnd.randbytes(2_000_000); open(os.path.join(base, "during.bin"), "wb").write(b)
    check(wait(lambda: acct_state() == "AUTH_REQUIRED", 150), "account moves to AUTH_REQUIRED (state=%s)" % acct_state())
    time.sleep(8)
    ops = [o for o in q("select state,last_error from operations where state not in ('DONE','CANCELLED') and op_id > ?", first_op)]
    check(all(s != "FAILED" for s, _ in ops), f"queued work is kept, not failed: {ops[:3]}")
    s = time.time(); names = os.listdir(base); t_list = time.time() - s
    check("before.bin" in names and t_list < 2, f"listing still instant offline-style ({t_list:.2f}s)")
    check(md5(open(os.path.join(base, "before.bin"), "rb").read()) == md5(a), "already-cached file still readable")
    check(md5(open(os.path.join(base, "during.bin"), "rb").read()) == md5(b), "file written while signed out is readable locally")
    setfault("none")
    print("  restoring the account as a real sign-in would, then restarting Core")
    q("update accounts set state='ACTIVE' where state='AUTH_REQUIRED'", write=True)
    restart_core()
    check(wait(lambda: synced("during.bin", md5(b)), 180), "after sign-in the waiting upload finishes and matches Drive")

    print("== account storage full")
    setfault("full")
    c = rnd.randbytes(1_500_000); open(os.path.join(base, "full.bin"), "wb").write(c)
    check(wait(lambda: q("select count(*) from operations where state='BLOCKED'")[0][0] > 0, 90), "upload becomes BLOCKED (account is full)")
    check(md5(open(os.path.join(base, "full.bin"), "rb").read()) == md5(c), "blocked file stays readable locally")
    check(q("select count(*) from operations where state='FAILED' and kind like 'UPLOAD%' and last_error like '%quota%'")[0][0] == 0, "nothing was failed")
    setfault("none")
    print("  space is available again; waiting for the next quota refresh to unblock (up to 12 min)")
    check(wait(lambda: synced("full.bin", md5(c)), 720), "blocked upload resumes by itself and matches Drive")
finally:
    setfault("none")
    q("update accounts set state='ACTIVE' where state='AUTH_REQUIRED'", write=True)
    shutil.rmtree(base, ignore_errors=True)
print("RESULT:", "PASS" if bad == 0 else f"{bad} problem(s)")
sys.exit(1 if bad else 0)

