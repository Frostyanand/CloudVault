-- Claiming the next op and coalescing a new one must not scan the whole queue (hundreds of thousands of small files).
CREATE INDEX IF NOT EXISTS ix_ops_pending ON operations(account_id, kind, op_id) WHERE state IN ('PENDING','WAIT_RETRY','WAIT_BUDGET');
CREATE INDEX IF NOT EXISTS ix_ops_item_live ON operations(item_id, op_id) WHERE state IN ('PENDING','RUNNING','WAIT_RETRY','WAIT_BUDGET','BLOCKED');
