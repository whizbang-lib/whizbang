-- Whizbang Perspective Schema Snippets
-- Reusable SQL DDL blocks for perspective table generation

#region CREATE_TABLE_SNIPPET
-- Perspective: __CLASS_NAME__
-- Estimated size: ~__ESTIMATED_SIZE__ bytes
CREATE TABLE IF NOT EXISTS __STORE_NAME__ (
  id UUID NOT NULL DEFAULT gen_random_uuid(),
  deleted_id UUID NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000',
  deleted_at TIMESTAMPTZ,
  data JSONB NOT NULL,
  metadata JSONB NOT NULL,
  scope JSONB,
  created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  version BIGINT NOT NULL DEFAULT 0,
  CONSTRAINT wh_live_has_no_deleted_at CHECK (deleted_id <> '00000000-0000-0000-0000-000000000000'::uuid OR deleted_at IS NULL),
  CONSTRAINT wh_deleted_has_deleted_at CHECK (deleted_id = '00000000-0000-0000-0000-000000000000'::uuid OR deleted_at IS NOT NULL),
  PRIMARY KEY (id, deleted_id)
);
-- #3063: a table an earlier release created gains its life columns; the perspective-life-keys maintenance step
-- validates the checks and swaps its key to (id, deleted_id) once no earlier release is live.
ALTER TABLE __STORE_NAME__ ADD COLUMN IF NOT EXISTS deleted_id UUID NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000';
ALTER TABLE __STORE_NAME__ ADD COLUMN IF NOT EXISTS deleted_at TIMESTAMPTZ;
#endregion

#region CREATE_INDEXES_SNIPPET
-- Indexes for __TABLE_NAME__ (on its store, __STORE_NAME__)
-- No updated_at index (#2087): it keeps every update from being HOT. A table that declares row retention gets
-- it from the managed-object reconcile; a model that queries UpdatedAt declares it with
-- [PerspectiveIndex(PerspectiveRowColumns.UpdatedAt)]. The one an earlier release built here is retired.
__METADATA_GIN_INDEX__

-- Retrofit any historical broken tenant index. The old snippet keyed on
-- 'tenant_id' but PerspectiveScope serializes TenantId as 't', so the index
-- never matched any row and queries fell back to seq_scan. Drop only when
-- the indexdef shows the broken expression so we don't disturb a correctly-
-- created same-named index on later startups.
DO $$
BEGIN
  IF EXISTS (
    SELECT 1 FROM pg_indexes
    WHERE schemaname = current_schema()
      AND indexname = 'ix___TABLE_NAME___tenant'
      AND indexdef LIKE '%scope->>''tenant_id''%'
  ) THEN
    EXECUTE 'DROP INDEX IF EXISTS ix___TABLE_NAME___tenant';
  END IF;
END $$;

-- Scope filter indexes: keys match PerspectiveScope's [JsonPropertyName] short
-- form (t/u/o/c). EFCoreFilterableLensQuery emits WHERE scope->>'t' = ? etc.,
-- and these btree functional indexes are what makes the planner pick index
-- scan instead of seq_scan on large perspective tables.
CREATE INDEX IF NOT EXISTS ix___TABLE_NAME___tenant ON __STORE_NAME__((scope->>'t')) WHERE scope IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix___TABLE_NAME___user ON __STORE_NAME__((scope->>'u')) WHERE scope IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix___TABLE_NAME___organization ON __STORE_NAME__((scope->>'o')) WHERE scope IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix___TABLE_NAME___customer ON __STORE_NAME__((scope->>'c')) WHERE scope IS NOT NULL;
#endregion
