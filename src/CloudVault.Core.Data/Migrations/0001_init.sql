CREATE TABLE accounts (
  account_id        TEXT PRIMARY KEY,
  email             TEXT NOT NULL UNIQUE,
  label             TEXT NOT NULL UNIQUE,
  google_user_id    TEXT NOT NULL,
  root_file_id      TEXT,
  token_blob        BLOB,
  state             TEXT NOT NULL,
  paused            INTEGER NOT NULL DEFAULT 0,
  page_token        TEXT,
  crawl_state       TEXT NOT NULL DEFAULT 'NONE',
  crawl_next_page   TEXT,
  quota_limit       INTEGER, quota_usage INTEGER, quota_drive INTEGER, quota_trash INTEGER,
  quota_updated_at  INTEGER,
  last_error        TEXT,
  created_at        INTEGER NOT NULL, updated_at INTEGER NOT NULL
);

CREATE TABLE items (
  item_id           INTEGER PRIMARY KEY AUTOINCREMENT,
  account_id        TEXT NOT NULL REFERENCES accounts(account_id) ON DELETE CASCADE,
  drive_id          TEXT,
  parent_item_id    INTEGER REFERENCES items(item_id),
  drive_name        TEXT NOT NULL,
  win_name          TEXT NOT NULL,
  win_name_key      TEXT NOT NULL,
  is_folder         INTEGER NOT NULL,
  kind              TEXT NOT NULL,
  mime_type         TEXT,
  size              INTEGER NOT NULL DEFAULT 0,
  md5               TEXT,
  head_revision_id  TEXT,
  version           INTEGER,
  created_time      INTEGER, modified_time INTEGER,
  web_view_link     TEXT,
  shortcut_target   TEXT,
  trashed           INTEGER NOT NULL DEFAULT 0,
  local_state       TEXT NOT NULL DEFAULT 'SYNCED',
  updated_at        INTEGER NOT NULL
);
CREATE UNIQUE INDEX ix_items_drive  ON items(account_id, drive_id) WHERE drive_id IS NOT NULL;
CREATE UNIQUE INDEX ix_items_child  ON items(parent_item_id, win_name_key) WHERE trashed = 0;
CREATE INDEX ix_items_parent        ON items(parent_item_id) WHERE trashed = 0;

CREATE TABLE cache_files (
  item_id          INTEGER PRIMARY KEY REFERENCES items(item_id) ON DELETE CASCADE,
  head_revision_id TEXT NOT NULL,
  path             TEXT NOT NULL,
  size             INTEGER NOT NULL,
  bytes_present    INTEGER NOT NULL DEFAULT 0,
  complete         INTEGER NOT NULL DEFAULT 0,
  verified         INTEGER NOT NULL DEFAULT 0,
  last_access      INTEGER NOT NULL,
  access_count     INTEGER NOT NULL DEFAULT 0
);
CREATE TABLE cache_blocks (
  item_id   INTEGER NOT NULL REFERENCES cache_files(item_id) ON DELETE CASCADE,
  chunk_no  INTEGER NOT NULL,
  bitmap    BLOB NOT NULL,
  PRIMARY KEY (item_id, chunk_no)
);
CREATE INDEX ix_cache_lru ON cache_files(last_access);

CREATE TABLE local_files (
  item_id          INTEGER PRIMARY KEY REFERENCES items(item_id),
  path             TEXT NOT NULL,
  base_revision_id TEXT,
  base_md5         TEXT,
  dirty            INTEGER NOT NULL,
  open_handles     INTEGER NOT NULL DEFAULT 0,
  last_write       INTEGER NOT NULL
);

CREATE TABLE pins (
  pin_id      INTEGER PRIMARY KEY,
  item_id     INTEGER NOT NULL UNIQUE REFERENCES items(item_id) ON DELETE CASCADE,
  recursive   INTEGER NOT NULL,
  created_at  INTEGER NOT NULL
);

CREATE TABLE operations (
  op_id         INTEGER PRIMARY KEY,
  account_id    TEXT NOT NULL REFERENCES accounts(account_id),
  kind          TEXT NOT NULL,
  item_id       INTEGER NOT NULL,
  payload       TEXT NOT NULL,
  depends_on    INTEGER REFERENCES operations(op_id),
  state         TEXT NOT NULL,
  attempts      INTEGER NOT NULL DEFAULT 0,
  next_attempt  INTEGER,
  idempotency_key TEXT NOT NULL UNIQUE,
  upload_session_uri TEXT, upload_offset INTEGER,
  bytes_total   INTEGER, bytes_done INTEGER,
  last_error    TEXT,
  created_at    INTEGER NOT NULL, updated_at INTEGER NOT NULL
);
CREATE INDEX ix_ops_ready ON operations(account_id, state, next_attempt);

CREATE TABLE conflicts (
  conflict_id   INTEGER PRIMARY KEY,
  item_id       INTEGER NOT NULL,
  conflict_item_id INTEGER,
  reason        TEXT NOT NULL,
  detected_at   INTEGER NOT NULL,
  resolved      INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE upload_ledger (
  account_id TEXT NOT NULL, ts INTEGER NOT NULL, bytes INTEGER NOT NULL
);
CREATE INDEX ix_ledger ON upload_ledger(account_id, ts);

CREATE TABLE history (
  id INTEGER PRIMARY KEY, account_id TEXT, ts INTEGER NOT NULL,
  kind TEXT NOT NULL, path TEXT, bytes INTEGER, result TEXT NOT NULL, message TEXT
);

CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);

CREATE TABLE crawl_buffer (
  account_id TEXT NOT NULL, drive_id TEXT NOT NULL, parent_drive_id TEXT, json TEXT NOT NULL,
  PRIMARY KEY (account_id, drive_id)
);
