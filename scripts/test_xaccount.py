"""Live test of 'Move to account' (spec 16.2) against two real test accounts. Usage: python -u scripts/test_xaccount.py Y:\\ <labelA> <labelB>"""
import hashlib, json, os, random, subprocess, sys, time, uuid
drive, A, B = sys.argv[1], sys.argv[2], sys.argv[3]
core = os.path.join(os.path.dirname(__file__), '..', 'src', 'CloudVault.Core', 'bin', 'Debug', 'net10.0-windows', 'CloudVault.Core.exe')
def rpc(*a):
    r = subprocess.run([core, '--rpc', *a], capture_output=True, text=True); 
    if r.returncode: raise SystemExit('rpc failed: ' + r.stderr[-400:])
    return json.loads(r.stdout)
def md5(p):
    h = hashlib.md5()
    with open(p, 'rb') as f:
        for c in iter(lambda: f.read(1 << 20), b''): h.update(c)
    return h.hexdigest()
_calm = [0]
def idle():
    # idle for several checks in a row: ops are enqueued a moment after the files are written
    _calm[0] = _calm[0] + 1 if all(a['OpsQueued'] == 0 and a['OpsRunning'] == 0 for a in rpc('accounts')) else 0
    return _calm[0] >= 4
def wait(cond, secs, what):
    end = time.time() + secs
    while time.time() < end:
        if cond(): return
        time.sleep(3)
    raise SystemExit('TIMEOUT waiting for ' + what)
tag = 'cv-xmove-' + uuid.uuid4().hex[:6]
src = os.path.join(drive, A, tag); rnd = random.Random(7)
os.makedirs(os.path.join(src, 'sub', 'deep'))
files = {}
for rel, n in [('a.txt', 100), ('empty.bin', 0), ('big.bin', 9_000_000), ('sub\\b.docx', 600_000), ('sub\\deep\\c.jpg', 2_500_000), ('sub\\deep\\unicode-é ü.txt', 321)]:
    p = os.path.join(src, rel); open(p, 'wb').write(rnd.randbytes(n)); files[rel] = (md5(p), n)
print('created', tag, len(files), 'files'); time.sleep(5); wait(idle, 300, 'upload to account A'); print('uploaded to A')
dst_root = os.path.join(drive, B)
accounts = {a['Label']: a['AccountId'] for a in rpc('accounts')}
t0 = time.time()
print(rpc('move', accounts[B], '\\' + B, '\\' + A + '\\' + tag))
dst = os.path.join(dst_root, tag)
time.sleep(5); wait(idle, 600, 'move to finish'); print('move finished in %.0fs' % (time.time() - t0))
problems = []
def tree(root):
    out = {}
    for d, _, fs in os.walk(root):
        for f in fs: out[os.path.relpath(os.path.join(d, f), root)] = os.path.join(d, f)
    return out
wait(lambda: os.path.isdir(dst), 60, 'destination folder')
got = tree(dst)
for rel, (m, n) in files.items():
    if rel not in got: problems.append('missing in B: ' + rel); continue
    if os.path.getsize(got[rel]) != n or md5(got[rel]) != m: problems.append('content differs in B: ' + rel)
for rel in got:
    if rel not in files: problems.append('unexpected in B: ' + rel)
time.sleep(10)
if os.path.exists(src) and tree(src): problems.append('originals still visible in A: ' + str(list(tree(src))[:3]))
print('B ->', sorted(got)); print('RESULT:', 'PASS' if not problems else 'FAIL ' + str(problems))
