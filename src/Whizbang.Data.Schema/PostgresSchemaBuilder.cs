// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using Whizbang.Data.Schema;
using Whizbang.Data.Schema.Schemas;

namespace Whizbang.Data.Postgres.Schema;

/// <summary>
/// Builds Postgres DDL (Data Definition Language) from database-agnostic schema definitions.
/// Generates CREATE TABLE and CREATE INDEX statements with proper Postgres syntax.
/// </summary>
/// <docs>data/schema-generation-pattern</docs>
/// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildCreateTable_SimpleTable_GeneratesCreateStatementAsync</tests>
/// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildCreateTable_WithMultipleColumns_GeneratesAllColumnsAsync</tests>
/// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildCreateTable_WithDefaultValue_GeneratesDefaultClauseAsync</tests>
/// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildCreateTable_WithUniqueColumn_GeneratesUniqueConstraintAsync</tests>
/// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildCreateTable_PerspectivePrefix_UsesPerspectivePrefixAsync</tests>
/// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildCreateIndex_SimpleIndex_GeneratesCreateIndexAsync</tests>
/// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildCreateIndex_CompositeIndex_GeneratesMultiColumnIndexAsync</tests>
/// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildCreateIndex_UniqueIndex_GeneratesUniqueIndexAsync</tests>
/// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildInfrastructureSchema_GeneratesAllTablesAsync</tests>
/// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildInfrastructureSchema_GeneratesAllIndexesAsync</tests>
/// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildInfrastructureSchema_InboxTable_HasCorrectStructureAsync</tests>
/// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildInfrastructureSchema_OutboxTable_HasCorrectDefaultsAsync</tests>
/// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildInfrastructureSchema_EventStoreTable_HasUniqueConstraintAsync</tests>
/// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildInfrastructureSchema_CustomPrefix_UsesCustomPrefixAsync</tests>
public class PostgresSchemaBuilder : ISchemaBuilder {
  private const string DEFAULT_SCHEMA = "public";

  /// <inheritdoc />
  public string DatabaseEngine => "Postgres";

  /// <summary>
  /// Singleton instance for easy static access (backward compatibility).
  /// </summary>
  public static readonly PostgresSchemaBuilder Instance = new();

  /// <summary>
  /// Quotes a PostgreSQL identifier to handle reserved keywords (e.g., "user", "table", "select").
  /// Always quotes to ensure safety regardless of the identifier value.
  /// Example: "user" → "\"user\"", "bff" → "\"bff\""
  /// </summary>
  // A quote inside the name is doubled, as PostgreSQL writes it inside a quoted identifier (#3535): written once it
  // ends the identifier. The rule PgIdentifier.Quote applies in the data packages, which this package cannot reference.
  private static string _quoteIdentifier(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
  /// <summary>
  /// Builds a CREATE TABLE statement for a single table definition.
  /// </summary>
  /// <param name="table">Table definition to convert to SQL</param>
  /// <param name="prefix">Table name prefix (e.g., "wb_" or "wb_per_")</param>
  /// <param name="schema">Optional schema name (e.g., "inventory", "bff"). If null, no schema qualification is used.</param>
  /// <returns>Complete CREATE TABLE statement with all columns and constraints</returns>
  /// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildCreateTable_SimpleTable_GeneratesCreateStatementAsync</tests>
  /// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildCreateTable_WithMultipleColumns_GeneratesAllColumnsAsync</tests>
  /// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildCreateTable_WithDefaultValue_GeneratesDefaultClauseAsync</tests>
  /// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildCreateTable_WithUniqueColumn_GeneratesUniqueConstraintAsync</tests>
  /// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildCreateTable_PerspectivePrefix_UsesPerspectivePrefixAsync</tests>
  public string BuildCreateTable(TableDefinition table, string prefix, string? schema = null) {
    var sb = new StringBuilder();
    var tableName = $"{prefix}{table.Name}";
    // "public" is the default Postgres schema - no qualification needed
    // Quote schema names to handle PostgreSQL reserved keywords (e.g., "user")
    var qualifiedTableName = string.IsNullOrEmpty(schema) || schema == DEFAULT_SCHEMA ? tableName : $"{_quoteIdentifier(schema)}.{tableName}";

    sb.AppendLine($"CREATE TABLE IF NOT EXISTS {qualifiedTableName} (");

    // Collect primary key columns for composite PK detection
    var primaryKeyColumns = table.Columns.Where(c => c.PrimaryKey).Select(c => c.Name).ToList();
    var hasCompositePrimaryKey = primaryKeyColumns.Count > 1;

    var columnDefinitions = new List<string>();
    foreach (var column in table.Columns) {
      // Don't add inline PRIMARY KEY for composite primary keys
      columnDefinitions.Add(_buildColumnDefinition(column, suppressInlinePrimaryKey: hasCompositePrimaryKey));
    }

    sb.AppendJoin(",\n", columnDefinitions.Select(c => $"  {c}")).AppendLine();

    // Add composite primary key constraint after columns
    if (hasCompositePrimaryKey) {
      var pkColumns = string.Join(", ", primaryKeyColumns);
      sb.AppendLine(",");
      sb.AppendLine($"  CONSTRAINT pk_{table.Name} PRIMARY KEY ({pkColumns})");
    }

    // Add unique constraints after columns
    if (table.UniqueConstraints.Length > 0) {
      foreach (var constraint in table.UniqueConstraints) {
        var columns = string.Join(", ", constraint.Columns);
        sb.AppendLine(",");
        sb.AppendLine($"  CONSTRAINT {constraint.Name} UNIQUE ({columns})");
      }
    }

    sb.AppendLine(");");

    // Backfill missing columns on existing tables. CREATE TABLE IF NOT EXISTS is a
    // no-op when the table is already there, so any columns added to the schema
    // after the table's original deployment wouldn't otherwise exist. Emitting
    // ALTER TABLE ADD COLUMN IF NOT EXISTS for every column keeps the schema build
    // idempotent: fresh databases get the columns from CREATE TABLE; existing ones
    // get added columns here. Index creation that follows can safely reference any
    // column the schema declares.
    foreach (var column in table.Columns) {
      // Columns whose lifecycle is owned by forward migrations (e.g. the event-store's offloaded
      // event_data/metadata, which a later migration drops) must NOT be re-asserted here: an
      // ADD COLUMN … NOT NULL that re-adds a dropped column to a non-empty table fails with 23502.
      // They still come from CREATE TABLE for fresh databases; the base ensure defers to migrations.
      if (column.BackfillExempt) {
        continue;
      }

      // Inline PRIMARY KEY is part of CREATE TABLE only; ADD COLUMN that re-asserts
      // PRIMARY KEY against an existing table would error. The composite PK branch
      // already suppresses inline PRIMARY KEY for the CREATE; this is the same
      // pattern for the backfill path.
      var addColumnDef = _buildColumnDefinition(column, suppressInlinePrimaryKey: true);
      sb.AppendLine($"ALTER TABLE {qualifiedTableName} ADD COLUMN IF NOT EXISTS {addColumnDef};");
    }

    return sb.ToString();
  }

  /// <summary>
  /// Builds a single column definition line.
  /// </summary>
  /// <param name="column">Column definition to convert to SQL</param>
  /// <param name="suppressInlinePrimaryKey">If true, don't add inline PRIMARY KEY (for composite PKs)</param>
  private static string _buildColumnDefinition(ColumnDefinition column, bool suppressInlinePrimaryKey = false) {
    var parts = new List<string>();

    // Column name and type
    var sqlType = PostgresTypeMapper.MapDataType(column.DataType, column.MaxLength);
    parts.Add($"{column.Name} {sqlType}");

    // Nullability
    parts.Add(column.Nullable ? "NULL" : "NOT NULL");

    // Default value
    if (column.DefaultValue is not null) {
      var defaultValue = PostgresTypeMapper.MapDefaultValue(column.DefaultValue);
      parts.Add($"DEFAULT {defaultValue}");
    }

    // Unique constraint
    if (column.Unique) {
      parts.Add("UNIQUE");
    }

    // Primary key (only add inline if not suppressed for composite PK)
    if (column.PrimaryKey && !suppressInlinePrimaryKey) {
      parts.Add("PRIMARY KEY");
    }

    return string.Join(" ", parts);
  }

  /// <summary>
  /// Builds the CREATE INDEX statements a table's ensure may assert: every declared index except one
  /// that names a column the ensure does not assert.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A <see cref="ColumnDefinition.BackfillExempt"/> column is one whose lifecycle belongs to a forward
  /// migration, typically because a migration drops it. The ensure deliberately skips re-adding it. An
  /// index over that column has to be skipped for the same reason and was not: the ensure runs before
  /// the migrations on every startup, so the boot after a migration dropped the column, CREATE INDEX
  /// named a column that no longer existed and the service failed to start and never became ready. A
  /// fresh database does not show it, because CREATE TABLE still declares the column, which is what
  /// made it look like a regression from nowhere one restart after a clean deploy.
  /// </para>
  /// <para>
  /// The rule this encodes: the ensure never asserts an index over a column it does not assert. Until
  /// now that was a convention kept by hand, by remembering to delete the index from the descriptor at
  /// the same time as marking the column exempt. Nothing enforced it, and forgetting it broke startup
  /// rather than anything earlier and cheaper.
  /// </para>
  /// </remarks>
  /// <param name="table">Table whose indexes to emit.</param>
  /// <param name="prefix">Infrastructure table-name prefix.</param>
  /// <param name="schemaName">Schema the table lives in.</param>
  /// <docs>contributors/data-engines/writing-migrations</docs>
  /// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildCreateIndexes_IndexOverABackfillExemptColumn_IsNotAssertedAsync</tests>
  public string BuildCreateIndexes(TableDefinition table, string prefix, string? schemaName = null) {
    ArgumentNullException.ThrowIfNull(table);
    var exempt = new HashSet<string>(
      table.Columns.Where(c => c.BackfillExempt).Select(c => c.Name),
      StringComparer.OrdinalIgnoreCase);

    var sb = new StringBuilder();
    foreach (var index in table.Indexes) {
      // An index is asserted only when every column it names is. One exempt column is enough to make
      // the whole statement fail, so one is enough to skip it.
      if (index.Columns.Any(exempt.Contains)) {
        continue;
      }
      sb.AppendLine(BuildCreateIndex(index, table.Name, prefix, schemaName));
    }
    return sb.ToString();
  }

  /// <summary>
  /// Builds a CREATE INDEX statement for a single index definition.
  /// </summary>
  /// <param name="index">Index definition to convert to SQL</param>
  /// <param name="tableName">Table name (without prefix)</param>
  /// <param name="prefix">Table name prefix (e.g., "wb_")</param>
  /// <param name="schema">Optional schema name (e.g., "inventory", "bff"). If null, no schema qualification is used.</param>
  /// <returns>Complete CREATE INDEX statement with optional WHERE clause for partial indexes</returns>
  /// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildCreateIndex_SimpleIndex_GeneratesCreateIndexAsync</tests>
  /// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildCreateIndex_CompositeIndex_GeneratesMultiColumnIndexAsync</tests>
  /// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildCreateIndex_UniqueIndex_GeneratesUniqueIndexAsync</tests>
  public string BuildCreateIndex(IndexDefinition index, string tableName, string prefix, string? schema = null) {
    var fullTableName = $"{prefix}{tableName}";
    // "public" is the default Postgres schema - no qualification needed
    // Quote schema names to handle PostgreSQL reserved keywords (e.g., "user")
    var qualifiedTableName = string.IsNullOrEmpty(schema) || schema == DEFAULT_SCHEMA ? fullTableName : $"{_quoteIdentifier(schema)}.{fullTableName}";
    var unique = index.Unique ? "UNIQUE " : "";
    var columns = string.Join(", ", index.Columns);
    var whereClause = index.WhereClause != null ? $" WHERE {index.WhereClause}" : "";

    return $"CREATE {unique}INDEX IF NOT EXISTS {index.Name} ON {qualifiedTableName} ({columns}){whereClause};";
  }

  /// <summary>
  /// Builds a CREATE SEQUENCE statement for a single sequence definition.
  /// </summary>
  /// <param name="sequence">Sequence definition to convert to SQL</param>
  /// <param name="prefix">Sequence name prefix (e.g., "wh_")</param>
  /// <param name="schema">Optional schema name (e.g., "inventory", "bff"). If null, no schema qualification is used.</param>
  /// <returns>Complete CREATE SEQUENCE statement</returns>
  public string BuildCreateSequence(SequenceDefinition sequence, string prefix, string? schema = null) {
    var sequenceName = $"{prefix}{sequence.Name}";
    // "public" is the default Postgres schema - no qualification needed
    // Quote schema names to handle PostgreSQL reserved keywords (e.g., "user")
    var qualifiedSequenceName = string.IsNullOrEmpty(schema) || schema == DEFAULT_SCHEMA ? sequenceName : $"{_quoteIdentifier(schema)}.{sequenceName}";
    return $"CREATE SEQUENCE IF NOT EXISTS {qualifiedSequenceName} START WITH {sequence.StartValue} INCREMENT BY {sequence.IncrementBy};";
  }

  /// <summary>
  /// Builds complete Postgres schema with all infrastructure tables and indexes.
  /// Generates SQL for inbox, outbox, event_store, request_response, and sequences tables.
  /// </summary>
  /// <param name="config">Schema configuration with prefix settings</param>
  /// <returns>Complete DDL script for all infrastructure tables</returns>
  /// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildInfrastructureSchema_GeneratesAllTablesAsync</tests>
  /// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildInfrastructureSchema_GeneratesAllIndexesAsync</tests>
  /// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildInfrastructureSchema_InboxTable_HasCorrectStructureAsync</tests>
  /// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildInfrastructureSchema_OutboxTable_HasCorrectDefaultsAsync</tests>
  /// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildInfrastructureSchema_EventStoreTable_HasUniqueConstraintAsync</tests>
  /// <tests>tests/Whizbang.Data.Schema.Tests/PostgresSchemaBuilderTests.cs:BuildInfrastructureSchema_CustomPrefix_UsesCustomPrefixAsync</tests>
  public string BuildInfrastructureSchema(SchemaConfiguration config) {
    var sb = new StringBuilder();

    // No clock stamp and nothing else per call: the schema bootstrap hashes this script to recognize
    // a closure it has already applied, so two instances of one release must produce one text.
    sb.AppendLine("-- Whizbang Infrastructure Schema for Postgres");
    sb.AppendLine($"-- Infrastructure Prefix: {config.InfrastructurePrefix}");
    sb.AppendLine($"-- Perspective Prefix: {config.PerspectivePrefix}");
    sb.AppendLine($"-- Schema: {config.SchemaName}");
    sb.AppendLine();

    // Create schema if not using default "public" schema
    // Quote schema name to handle PostgreSQL reserved keywords (e.g., "user")
    if (!string.IsNullOrEmpty(config.SchemaName) && config.SchemaName != DEFAULT_SCHEMA) {
      sb.AppendLine("-- Create schema for service isolation");
      sb.AppendLine($"CREATE SCHEMA IF NOT EXISTS {_quoteIdentifier(config.SchemaName)};");
      sb.AppendLine();
    }

    // Build all infrastructure tables from C# schema definitions
    var tables = new[] {
      (ServiceInstancesSchema.Table, "Service Instances - Distributed work coordination"),
      (ActiveStreamsSchema.Table, "Active Streams - Ephemeral stream coordination"),
      (MessageDeduplicationSchema.Table, "Message Deduplication - Permanent idempotency tracking"),
      (InboxSchema.Table, "Inbox - Message deduplication and idempotency"),
      (OutboxSchema.Table, "Outbox - Transactional messaging pattern"),
      (EventStoreSchema.Table, "Event Store - Event sourcing and audit trail"),
      // NOTE: PerspectiveEventsSchema.Table is created by migration 009, not by base schema
      (PerspectiveCursorsSchema.Table, "Perspective Cursors - Read model projection tracking (cursor-style)"),
      // NOTE: LifecycleCompletionsSchema.Table is created by migration 035, not by base schema
      (PerspectiveSnapshotsSchema.Table, "Perspective Snapshots - Periodic state snapshots for efficient rewind"),
      (MessageAssociationsSchema.Table, "Message Associations - Message type to consumer mappings"),
      (PerspectiveRegistrySchema.Table, "Perspective Registry - CLR type to table name mappings with schema JSON"),
      (MessageTypeRegistrySchema.Table, "Message Type Registry - Universal catalog of registered message/perspective types with optional [PinnedId] metadata"),
      (RequestResponseSchema.Table, "Request/Response - Async request/response tracking"),
      (SequencesSchema.Table, "Sequences - Distributed sequence generation")
    };

    foreach (var (table, description) in tables) {
      sb.AppendLine($"-- {description}");
      sb.AppendLine(BuildCreateTable(table, config.InfrastructurePrefix, config.SchemaName));

      sb.Append(BuildCreateIndexes(table, config.InfrastructurePrefix, config.SchemaName));

      sb.AppendLine();
    }

    // Build infrastructure sequences
    var sequences = new[] {
      (new SequenceDefinition("event_sequence"), "Event Sequence - Global sequence for event ordering across all streams")
    };

    foreach (var (sequence, description) in sequences) {
      sb.AppendLine($"-- {description}");
      sb.AppendLine(BuildCreateSequence(sequence, config.InfrastructurePrefix, config.SchemaName));
      sb.AppendLine();
    }

    return sb.ToString();
  }

  /// <summary>
  /// Builds a CREATE TABLE statement for a perspective table.
  /// Perspectives have fixed schema: stream_id (UUID PK), data (JSONB), version (BIGINT), updated_at (TIMESTAMPTZ).
  /// </summary>
  /// <param name="tableName">Full table name with prefix (e.g., "wh_per_product_dto")</param>
  /// <returns>Complete CREATE TABLE statement for perspective table</returns>
  public string BuildPerspectiveTable(string tableName) {
    var sb = new StringBuilder();

    sb.AppendLine($"CREATE TABLE IF NOT EXISTS {tableName} (");
    sb.AppendLine("  stream_id UUID NOT NULL PRIMARY KEY,");
    sb.AppendLine("  data JSONB NOT NULL,");
    sb.AppendLine("  version BIGINT NOT NULL,");
    sb.AppendLine("  updated_at TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP");
    sb.AppendLine(");");

    return sb.ToString();
  }
}
