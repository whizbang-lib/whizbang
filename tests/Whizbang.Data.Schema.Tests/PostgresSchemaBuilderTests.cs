// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using Whizbang.Data.Postgres.Schema;
using Whizbang.Data.Schema.Schemas;

namespace Whizbang.Data.Schema.Tests;

/// <summary>
/// Tests for PostgresSchemaBuilder - generates Postgres DDL from schema definitions.
/// Inherits from ISchemaBuilderContractTests to ensure compliance with ISchemaBuilder interface.
/// </summary>
[InheritsTests]
public class PostgresSchemaBuilderTests : ISchemaBuilderContractTests {
  protected override ISchemaBuilder CreateBuilder() => new PostgresSchemaBuilder();
  protected override string ExpectedDatabaseEngine => "Postgres";
  [Test]
  public async Task BuildCreateTable_SimpleTable_GeneratesCreateStatementAsync() {
    // Arrange
    var table = new TableDefinition(
      Name: "test_table",
      Columns: [new ColumnDefinition("id", WhizbangDataType.UUID, Nullable: false, PrimaryKey: true)]
    );
    var config = new SchemaConfiguration();

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildCreateTable(table, config.InfrastructurePrefix);

    // Assert
    await Assert.That(sql).Contains("CREATE TABLE IF NOT EXISTS wh_test_table");
    await Assert.That(sql).Contains("id UUID NOT NULL PRIMARY KEY");
  }

  [Test]
  public async Task BuildCreateTable_WithMultipleColumns_GeneratesAllColumnsAsync() {
    // Arrange
    var table = new TableDefinition(
      Name: "users",
      Columns:

      [
        new ColumnDefinition("id", WhizbangDataType.UUID, Nullable: false, PrimaryKey: true),
        new ColumnDefinition("name", WhizbangDataType.STRING, Nullable: false, MaxLength: 255),
        new ColumnDefinition("age", WhizbangDataType.INTEGER, Nullable: true)
,
      ]);
    var config = new SchemaConfiguration();

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildCreateTable(table, config.InfrastructurePrefix);

    // Assert
    await Assert.That(sql).Contains("id UUID NOT NULL PRIMARY KEY");
    await Assert.That(sql).Contains("name VARCHAR(255) NOT NULL");
    await Assert.That(sql).Contains("age INTEGER");
  }

  [Test]
  public async Task BuildCreateTable_BackfillExemptColumn_OmittedFromAddColumnBackfillAsync() {
    // A column whose lifecycle is owned by forward migrations (e.g. the offloaded event_data /
    // metadata that migration 078 drops) must NOT be re-added by the idempotent
    // ADD COLUMN IF NOT EXISTS backfill pass: re-adding a dropped NOT NULL column to a non-empty
    // table fails with 23502 (contains null values). It still belongs in the CREATE for fresh DBs.
    var table = new TableDefinition(
      Name: "offload_demo",
      Columns:
      [
        new ColumnDefinition("id", WhizbangDataType.UUID, Nullable: false, PrimaryKey: true),
        new ColumnDefinition("event_data", WhizbangDataType.JSON, Nullable: false, BackfillExempt: true),
      ]);
    var config = new SchemaConfiguration();

    var sql = PostgresSchemaBuilder.Instance.BuildCreateTable(table, config.InfrastructurePrefix);

    // Present in CREATE so fresh databases still get the column…
    await Assert.That(sql).Contains("event_data JSONB NOT NULL");
    // …but NOT re-asserted by the backfill pass (which is what breaks a DB past migration 078).
    await Assert.That(sql).DoesNotContain("ADD COLUMN IF NOT EXISTS event_data");
    // Non-exempt columns are still backfilled as before.
    await Assert.That(sql).Contains("ADD COLUMN IF NOT EXISTS id");
  }

  [Test]
  public async Task BuildCreateTable_WithDefaultValue_GeneratesDefaultClauseAsync() {
    // Arrange
    var table = new TableDefinition(
      Name: "events",
      Columns:

      [
        new ColumnDefinition("id", WhizbangDataType.UUID, Nullable: false, PrimaryKey: true),
        new ColumnDefinition(
          "created_at",
          WhizbangDataType.TIMESTAMP_TZ,
          Nullable: false,
          DefaultValue: DefaultValue.Function(DefaultValueFunction.DATE_TIME__NOW)
        )
,
      ]);
    var config = new SchemaConfiguration();

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildCreateTable(table, config.InfrastructurePrefix);

    // Assert
    await Assert.That(sql).Contains("created_at TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP");
  }

  [Test]
  public async Task BuildCreateTable_WithUniqueColumn_GeneratesUniqueConstraintAsync() {
    // Arrange
    var table = new TableDefinition(
      Name: "users",
      Columns:

      [
        new ColumnDefinition("id", WhizbangDataType.UUID, Nullable: false, PrimaryKey: true),
        new ColumnDefinition("email", WhizbangDataType.STRING, Nullable: false, Unique: true, MaxLength: 255)
,
      ]);
    var config = new SchemaConfiguration();

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildCreateTable(table, config.InfrastructurePrefix);

    // Assert
    await Assert.That(sql).Contains("email VARCHAR(255) NOT NULL UNIQUE");
  }

  [Test]
  public async Task BuildCreateTable_PerspectivePrefix_UsesPerspectivePrefixAsync() {
    // Arrange
    var table = new TableDefinition(
      Name: "product_dto",
      Columns: [new ColumnDefinition("id", WhizbangDataType.UUID, Nullable: false, PrimaryKey: true)]
    );
    var config = new SchemaConfiguration();

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildCreateTable(table, config.PerspectivePrefix);

    // Assert
    await Assert.That(sql).Contains("CREATE TABLE IF NOT EXISTS wh_per_product_dto");
  }

  [Test]
  public async Task BuildCreateIndex_SimpleIndex_GeneratesCreateIndexAsync() {
    // Arrange
    var index = new IndexDefinition(
      Name: "idx_users_email",
      Columns: ["email"]
    );
    const string tableName = "users";
    const string prefix = "wh_";

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildCreateIndex(index, tableName, prefix);

    // Assert
    await Assert.That(sql).Contains("CREATE INDEX IF NOT EXISTS idx_users_email");
    await Assert.That(sql).Contains("ON wh_users (email)");
  }

  [Test]
  public async Task BuildCreateIndex_CompositeIndex_GeneratesMultiColumnIndexAsync() {
    // Arrange
    var index = new IndexDefinition(
      Name: "idx_events_type_created",
      Columns: ["event_type", "created_at"]
    );
    const string tableName = "events";
    const string prefix = "wh_";

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildCreateIndex(index, tableName, prefix);

    // Assert
    await Assert.That(sql).Contains("CREATE INDEX IF NOT EXISTS idx_events_type_created");
    await Assert.That(sql).Contains("ON wh_events (event_type, created_at)");
  }

  [Test]
  public async Task BuildCreateIndex_UniqueIndex_GeneratesUniqueIndexAsync() {
    // Arrange
    var index = new IndexDefinition(
      Name: "idx_aggregate_version",
      Columns: ["aggregate_id", "version"],
      Unique: true
    );
    const string tableName = "event_store";
    const string prefix = "wh_";

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildCreateIndex(index, tableName, prefix);

    // Assert
    await Assert.That(sql).Contains("CREATE UNIQUE INDEX IF NOT EXISTS idx_aggregate_version");
    await Assert.That(sql).Contains("ON wh_event_store (aggregate_id, version)");
  }

  [Test]
  public async Task BuildInfrastructureSchema_GeneratesAllTablesAsync() {
    // Arrange
    var config = new SchemaConfiguration();

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildInfrastructureSchema(config);

    // Assert
    await Assert.That(sql).Contains("CREATE TABLE IF NOT EXISTS wh_inbox");
    await Assert.That(sql).Contains("CREATE TABLE IF NOT EXISTS wh_outbox");
    await Assert.That(sql).Contains("CREATE TABLE IF NOT EXISTS wh_event_store");
    await Assert.That(sql).Contains("CREATE TABLE IF NOT EXISTS wh_request_response");
    await Assert.That(sql).Contains("CREATE TABLE IF NOT EXISTS wh_sequences");
  }

  [Test]
  public async Task BuildInfrastructureSchema_GeneratesAllIndexesAsync() {
    // Arrange
    var config = new SchemaConfiguration();

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildInfrastructureSchema(config);

    // Assert
    // Inbox indexes. Only received_at: the work-state split moved the other seven to
    // wh_inbox_state, and the ensure must not re-create one the cutover migration dropped.
    await Assert.That(sql).Contains("CREATE INDEX IF NOT EXISTS idx_inbox_received_at");
    await Assert.That(sql).DoesNotContain("idx_inbox_processed_at")
      .Because("processed_at lives on wh_inbox_state now, and the ensure runs before the migrations "
        + "on every startup, so emitting this would put the index back the boot after it was dropped");

    // Outbox indexes
    await Assert.That(sql).Contains("CREATE INDEX IF NOT EXISTS idx_outbox_status_created_at");
    await Assert.That(sql).Contains("CREATE INDEX IF NOT EXISTS idx_outbox_published_at");

    // EventStore indexes
    await Assert.That(sql).Contains("CREATE UNIQUE INDEX IF NOT EXISTS idx_event_store_stream");
    await Assert.That(sql).Contains("CREATE UNIQUE INDEX IF NOT EXISTS idx_event_store_aggregate");
    await Assert.That(sql).Contains("CREATE INDEX IF NOT EXISTS idx_event_store_aggregate_type");

    // RequestResponse indexes
    await Assert.That(sql).Contains("CREATE UNIQUE INDEX IF NOT EXISTS idx_request_response_correlation");
    await Assert.That(sql).Contains("CREATE INDEX IF NOT EXISTS idx_request_response_status_created");
    await Assert.That(sql).Contains("CREATE INDEX IF NOT EXISTS idx_request_response_expires");
  }

  [Test]
  public async Task BuildInfrastructureSchema_InboxTable_HasCorrectStructureAsync() {
    // Arrange
    var config = new SchemaConfiguration();

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildInfrastructureSchema(config);

    // Assert
    await Assert.That(sql).Contains("message_id UUID NOT NULL PRIMARY KEY");
    await Assert.That(sql).Contains("message_type VARCHAR(500) NOT NULL");
    await Assert.That(sql).Contains("event_data JSONB NOT NULL");
    await Assert.That(sql).Contains("metadata JSONB NOT NULL");
    await Assert.That(sql).Contains("scope JSONB");
    await Assert.That(sql).Contains("processed_at TIMESTAMPTZ");
    await Assert.That(sql).Contains("received_at TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP");
  }

  [Test]
  public async Task BuildInfrastructureSchema_OutboxTable_HasCorrectDefaultsAsync() {
    // Arrange
    var config = new SchemaConfiguration();

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildInfrastructureSchema(config);

    // Assert - OutboxSchema uses integer status with bitflags
    await Assert.That(sql).Contains("status INTEGER NOT NULL DEFAULT 1");
    await Assert.That(sql).Contains("attempts INTEGER NOT NULL DEFAULT 0");
  }

  [Test]
  public async Task BuildInfrastructureSchema_EventStoreTable_HasUniqueConstraintAsync() {
    // Arrange
    var config = new SchemaConfiguration();

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildInfrastructureSchema(config);

    // Assert
    await Assert.That(sql).Contains("CREATE UNIQUE INDEX IF NOT EXISTS idx_event_store_aggregate");
    await Assert.That(sql).Contains("ON wh_event_store (aggregate_id, version)");
  }

  [Test]
  public new async Task BuildInfrastructureSchema_CustomPrefix_UsesCustomPrefixAsync() {
    // Arrange
    var config = new SchemaConfiguration(InfrastructurePrefix: "custom_");

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildInfrastructureSchema(config);

    // Assert
    await Assert.That(sql).Contains("CREATE TABLE IF NOT EXISTS custom_inbox");
    await Assert.That(sql).Contains("CREATE TABLE IF NOT EXISTS custom_outbox");
    await Assert.That(sql).Contains("CREATE TABLE IF NOT EXISTS custom_event_store");
  }

  [Test]
  public async Task BuildCreateSequence_SimpleSequence_GeneratesCreateSequenceAsync() {
    // Arrange
    var sequence = new SequenceDefinition("event_sequence");
    const string prefix = "wh_";

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildCreateSequence(sequence, prefix);

    // Assert
    await Assert.That(sql).Contains("CREATE SEQUENCE IF NOT EXISTS wh_event_sequence");
    await Assert.That(sql).Contains("START WITH 1");
    await Assert.That(sql).Contains("INCREMENT BY 1");
  }

  [Test]
  public async Task BuildCreateSequence_WithCustomStartValue_GeneratesCorrectStartAsync() {
    // Arrange
    var sequence = new SequenceDefinition("order_sequence", StartValue: 1000);
    const string prefix = "wh_";

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildCreateSequence(sequence, prefix);

    // Assert
    await Assert.That(sql).Contains("START WITH 1000");
  }

  [Test]
  public async Task BuildCreateSequence_WithCustomIncrement_GeneratesCorrectIncrementAsync() {
    // Arrange
    var sequence = new SequenceDefinition("batch_sequence", IncrementBy: 10);
    const string prefix = "wh_";

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildCreateSequence(sequence, prefix);

    // Assert
    await Assert.That(sql).Contains("INCREMENT BY 10");
  }

  [Test]
  public async Task BuildInfrastructureSchema_GeneratesEventSequenceAsync() {
    // Arrange
    var config = new SchemaConfiguration();

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildInfrastructureSchema(config);

    // Assert
    await Assert.That(sql).Contains("CREATE SEQUENCE IF NOT EXISTS wh_event_sequence");
    await Assert.That(sql).Contains("START WITH 1 INCREMENT BY 1");
  }

  [Test]
  public async Task BuildInfrastructureSchema_EventSequence_UsesCorrectPrefixAsync() {
    // Arrange
    var config = new SchemaConfiguration(InfrastructurePrefix: "custom_");

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildInfrastructureSchema(config);

    // Assert
    await Assert.That(sql).Contains("CREATE SEQUENCE IF NOT EXISTS custom_event_sequence");
  }

  // =============================================================================
  // Schema Quoting Tests - Ensures PostgreSQL reserved keywords are properly quoted
  // =============================================================================

  [Test]
  public async Task BuildInfrastructureSchema_SchemaNameHoldingAQuote_DoublesItAsync() {
    // A quote inside a quoted identifier is written twice; written once it ends the identifier and the rest is SQL.
    var config = new SchemaConfiguration(SchemaName: "fleet\"orders");

    var sql = PostgresSchemaBuilder.Instance.BuildInfrastructureSchema(config);

    await Assert.That(sql).Contains("CREATE SCHEMA IF NOT EXISTS \"fleet\"\"orders\";");
    await Assert.That(sql).Contains("\"fleet\"\"orders\".wh_inbox");
    await Assert.That(sql).DoesNotContain("\"fleet\"orders\"");
  }

  [Test]
  public async Task BuildInfrastructureSchema_WithReservedKeywordSchema_QuotesSchemaNameAsync() {
    // Arrange
    // "user" is a PostgreSQL reserved keyword that causes syntax errors if unquoted
    var config = new SchemaConfiguration(SchemaName: "user");

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildInfrastructureSchema(config);

    // Assert - Schema should be quoted with double quotes to handle reserved keywords
    await Assert.That(sql).Contains("CREATE SCHEMA IF NOT EXISTS \"user\"");
    await Assert.That(sql).Contains("\"user\".wh_inbox");
    await Assert.That(sql).Contains("\"user\".wh_outbox");
  }

  [Test]
  public async Task BuildInfrastructureSchema_WithSelectSchema_QuotesSchemaNameAsync() {
    // Arrange
    // "select" is another PostgreSQL reserved keyword
    var config = new SchemaConfiguration(SchemaName: "select");

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildInfrastructureSchema(config);

    // Assert
    await Assert.That(sql).Contains("CREATE SCHEMA IF NOT EXISTS \"select\"");
    await Assert.That(sql).Contains("\"select\".wh_event_store");
  }

  [Test]
  public async Task BuildInfrastructureSchema_WithTableSchema_QuotesSchemaNameAsync() {
    // Arrange
    // "table" is a PostgreSQL reserved keyword
    var config = new SchemaConfiguration(SchemaName: "table");

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildInfrastructureSchema(config);

    // Assert
    await Assert.That(sql).Contains("CREATE SCHEMA IF NOT EXISTS \"table\"");
  }

  [Test]
  public async Task BuildCreateTable_WithReservedKeywordSchema_QuotesSchemaInTableNameAsync() {
    // Arrange
    var table = new TableDefinition(
      Name: "test_table",
      Columns: [new ColumnDefinition("id", WhizbangDataType.UUID, Nullable: false, PrimaryKey: true)]
    );

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildCreateTable(table, "wh_", "user");

    // Assert - Schema should be quoted
    await Assert.That(sql).Contains("\"user\".wh_test_table");
  }

  [Test]
  public async Task BuildCreateIndex_WithReservedKeywordSchema_QuotesSchemaInTableNameAsync() {
    // Arrange
    var index = new IndexDefinition(
      Name: "idx_test",
      Columns: ["email"]
    );

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildCreateIndex(index, "users", "wh_", "user");

    // Assert - Schema should be quoted in the ON clause
    await Assert.That(sql).Contains("ON \"user\".wh_users");
  }

  [Test]
  public async Task BuildCreateSequence_WithReservedKeywordSchema_QuotesSchemaNameAsync() {
    // Arrange
    var sequence = new SequenceDefinition("event_sequence");

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildCreateSequence(sequence, "wh_", "user");

    // Assert - Schema should be quoted
    await Assert.That(sql).Contains("\"user\".wh_event_sequence");
  }

  [Test]
  public async Task BuildInfrastructureSchema_WithNormalSchema_StillQuotesSchemaNameAsync() {
    // Arrange
    // Even non-reserved schema names should be quoted for consistency
    var config = new SchemaConfiguration(SchemaName: "inventory");

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildInfrastructureSchema(config);

    // Assert - All schema names should be quoted for safety
    await Assert.That(sql).Contains("CREATE SCHEMA IF NOT EXISTS \"inventory\"");
    await Assert.That(sql).Contains("\"inventory\".wh_inbox");
  }

  [Test]
  public async Task BuildInfrastructureSchema_WithPublicSchema_OmitsSchemaQualificationAsync() {
    // Arrange
    // public schema is the default and doesn't need explicit qualification
    var config = new SchemaConfiguration(SchemaName: "public");

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildInfrastructureSchema(config);

    // Assert - public schema shouldn't create a separate CREATE SCHEMA statement
    // and table names shouldn't be prefixed with "public."
    await Assert.That(sql).DoesNotContain("public.wh_inbox");
    await Assert.That(sql).Contains("CREATE TABLE IF NOT EXISTS wh_inbox");
  }

  [Test]
  public async Task BuildInfrastructureSchema_WithEmptySchema_OmitsSchemaQualificationAsync() {
    // Arrange
    var config = new SchemaConfiguration(SchemaName: "");

    // Act
    var sql = PostgresSchemaBuilder.Instance.BuildInfrastructureSchema(config);

    // Assert - Empty schema should not add schema qualification
    await Assert.That(sql).Contains("CREATE TABLE IF NOT EXISTS wh_inbox");
    await Assert.That(sql).DoesNotContain("\"\".wh_inbox");
  }

  /// <summary>
  /// Locks the idempotent-upgrade contract: every column is also emitted as an
  /// `ALTER TABLE ADD COLUMN IF NOT EXISTS` after the `CREATE TABLE IF NOT EXISTS`,
  /// so existing databases get any newly-declared columns backfilled before
  /// downstream index / migration SQL references them. Regression lock for the
  /// `42703: column "snapshot_commit_sequence" does not exist` failure mode.
  /// </summary>
  [Test]
  public async Task BuildCreateTable_EmitsAlterTableAddColumnIfNotExistsPerColumnAsync() {
    var table = new TableDefinition(
      Name: "demo",
      Columns: [
        new ColumnDefinition("id", WhizbangDataType.UUID, Nullable: false, PrimaryKey: true),
        new ColumnDefinition("payload", WhizbangDataType.JSON, Nullable: false),
        new ColumnDefinition("added_later", WhizbangDataType.BIG_INT, Nullable: true),
      ]
    );

    var sql = PostgresSchemaBuilder.Instance.BuildCreateTable(table, "wh_");

    await Assert.That(sql).Contains("CREATE TABLE IF NOT EXISTS wh_demo");
    await Assert.That(sql).Contains("ALTER TABLE wh_demo ADD COLUMN IF NOT EXISTS id UUID NOT NULL");
    await Assert.That(sql).Contains("ALTER TABLE wh_demo ADD COLUMN IF NOT EXISTS payload JSONB NOT NULL");
    await Assert.That(sql).Contains("ALTER TABLE wh_demo ADD COLUMN IF NOT EXISTS added_later BIGINT NULL");
  }

  /// <summary>
  /// Idempotent column backfill must not re-assert PRIMARY KEY (Postgres rejects
  /// adding a duplicate PK constraint on an existing table). The backfill helper
  /// reuses the composite-PK suppression path to strip inline PK from each
  /// ADD COLUMN statement.
  /// </summary>
  [Test]
  public async Task BuildCreateTable_AddColumnIfNotExists_OmitsInlinePrimaryKeyAsync() {
    var table = new TableDefinition(
      Name: "demo_pk",
      Columns: [
        new ColumnDefinition("id", WhizbangDataType.UUID, Nullable: false, PrimaryKey: true),
      ]
    );

    var sql = PostgresSchemaBuilder.Instance.BuildCreateTable(table, "wh_");

    await Assert.That(sql).Contains("CREATE TABLE IF NOT EXISTS wh_demo_pk");
    // The CREATE TABLE keeps inline PRIMARY KEY.
    await Assert.That(sql).Contains("id UUID NOT NULL PRIMARY KEY");
    // The ALTER TABLE ADD COLUMN must NOT re-assert PRIMARY KEY.
    await Assert.That(sql).Contains("ALTER TABLE wh_demo_pk ADD COLUMN IF NOT EXISTS id UUID NOT NULL");
    await Assert.That(sql).DoesNotContain("ADD COLUMN IF NOT EXISTS id UUID NOT NULL PRIMARY KEY");
  }

  /// <summary>
  /// The ensure runs before the migrations on every startup. A column marked
  /// <c>BackfillExempt</c> is one a migration drops, so the ensure skips re-adding it; an index over
  /// that column has to be skipped for the same reason, or the boot after the migration ran names a
  /// column that no longer exists and the service never becomes ready (AB#18981).
  /// </summary>
  [Test]
  public async Task BuildCreateIndexes_IndexOverABackfillExemptColumn_IsNotAssertedAsync() {
    var table = new TableDefinition(
      Name: "widget",
      Columns: [
        new ColumnDefinition("id", WhizbangDataType.UUID, Nullable: false, PrimaryKey: true),
        new ColumnDefinition("kept", WhizbangDataType.STRING, Nullable: true),
        new ColumnDefinition("moved_away", WhizbangDataType.STRING, Nullable: true, BackfillExempt: true)
      ],
      Indexes: [
        new IndexDefinition(Name: "idx_widget_kept", Columns: ["kept"]),
        new IndexDefinition(Name: "idx_widget_moved_away", Columns: ["moved_away"]),
        new IndexDefinition(Name: "idx_widget_pair", Columns: ["kept", "moved_away"])
      ]);

    var sql = PostgresSchemaBuilder.Instance.BuildCreateIndexes(table, "wh_");

    await Assert.That(sql).Contains("idx_widget_kept")
      .Because("an index over columns the ensure asserts is still asserted; the guard must not throw "
             + "the healthy indexes out with the one it is there to stop");
    await Assert.That(sql).DoesNotContain("idx_widget_moved_away")
      .Because("the ensure does not re-add moved_away, so asserting an index on it names a column "
             + "that is gone the boot after the migration dropped it, and startup fails there rather "
             + "than anywhere cheaper");
    await Assert.That(sql).DoesNotContain("idx_widget_pair")
      .Because("one exempt column is enough to make the whole CREATE INDEX fail, so one is enough "
             + "to skip it; a composite index is not partially creatable");
  }

  [Test]
  public async Task BuildCreateIndexes_NoExemptColumns_AssertsEveryIndexAsync() {
    var table = new TableDefinition(
      Name: "widget",
      Columns: [
        new ColumnDefinition("id", WhizbangDataType.UUID, Nullable: false, PrimaryKey: true),
        new ColumnDefinition("name", WhizbangDataType.STRING, Nullable: true)
      ],
      Indexes: [new IndexDefinition(Name: "idx_widget_name", Columns: ["name"])]);

    var sql = PostgresSchemaBuilder.Instance.BuildCreateIndexes(table, "wh_");

    await Assert.That(sql).Contains("CREATE INDEX IF NOT EXISTS idx_widget_name")
      .Because("the guard is a filter on a known hazard, not a change to what a healthy table emits");
  }
}
