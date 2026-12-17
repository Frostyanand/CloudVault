-- Idle-CPU fix (D-034): the once-a-second progress queries filter on state='RUNNING' only and scanned the whole table.
CREATE INDEX IF NOT EXISTS ix_ops_running ON operations(kind) WHERE state='RUNNING';
