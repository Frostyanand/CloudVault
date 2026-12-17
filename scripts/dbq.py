import sqlite3,os,sys
c=sqlite3.connect(os.environ["LOCALAPPDATA"]+"/CloudVault/cloudvault.db")
for r in c.execute(sys.argv[1]): print(r)
