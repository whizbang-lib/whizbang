-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The SQLite driver's schema: the tables its stores read and write, nothing else (#3181). SqliteSchemaInitializer
-- applies it; every statement is idempotent, so it runs on every start.
--
-- Values are Microsoft.Data.Sqlite's own text forms: an identifier upper case with hyphens, an instant as
-- yyyy-MM-dd HH:mm:ss.FFFFFFFzzz.

-- Event store: one row per event, its whole envelope as JSON, ordered within its stream by sequence_number.
CREATE TABLE IF NOT EXISTS whizbang_event_store (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  stream_id TEXT NOT NULL,
  sequence_number INTEGER NOT NULL,
  envelope TEXT NOT NULL,
  created_at TEXT NOT NULL DEFAULT (datetime('now')),
  CONSTRAINT uq_whizbang_event_store_stream_sequence UNIQUE (stream_id, sequence_number)
);

CREATE INDEX IF NOT EXISTS ix_whizbang_event_store_stream_id ON whizbang_event_store (stream_id, sequence_number);

-- Request/response: a waiting request by its correlation id, and its response once one is saved.
CREATE TABLE IF NOT EXISTS whizbang_request_response (
  correlation_id TEXT PRIMARY KEY,
  request_id TEXT NOT NULL,
  response_envelope TEXT NULL,
  expires_at TEXT NOT NULL,
  created_at TEXT NOT NULL DEFAULT (datetime('now'))
);

CREATE INDEX IF NOT EXISTS ix_whizbang_request_response_expires_at ON whizbang_request_response (expires_at);

-- Sequences: one monotonic counter per key.
CREATE TABLE IF NOT EXISTS whizbang_sequences (
  sequence_key TEXT PRIMARY KEY,
  current_value INTEGER NOT NULL DEFAULT 0,
  last_updated_at TEXT NOT NULL DEFAULT (datetime('now'))
);
