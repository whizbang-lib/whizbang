// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Data.EFCore.Postgres.Configuration;

/// <summary>
/// EF Core configuration extensions for Whizbang infrastructure entities.
/// Uses C# 14 extension members syntax.
/// </summary>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WhizbangModelBuilderExtensionsTests.cs</tests>
public static class WhizbangModelBuilderExtensions {

  extension(ModelBuilder modelBuilder) {

    /// <summary>
    /// Configures Whizbang infrastructure entities (Inbox, Outbox, EventStore, ServiceInstance).
    /// Call this from your DbContext.OnModelCreating() before adding perspective configurations.
    /// Schema is set via HasDefaultSchema() in generated code.
    /// </summary>
    /// <param name="schema">Unused parameter for backward compatibility with generated code. Schema is set via HasDefaultSchema().</param>
    /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WhizbangModelBuilderExtensionsTests.cs:ConfigureWhizbangInfrastructure_ConfiguresInboxEntityAsync</tests>
    /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WhizbangModelBuilderExtensionsTests.cs:ConfigureWhizbangInfrastructure_ConfiguresOutboxEntityAsync</tests>
    /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WhizbangModelBuilderExtensionsTests.cs:ConfigureWhizbangInfrastructure_ConfiguresEventStoreEntityAsync</tests>
    /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WhizbangModelBuilderExtensionsTests.cs:ConfigureWhizbangInfrastructure_ConfiguresServiceInstanceEntityAsync</tests>
    /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WhizbangModelBuilderExtensionsTests.cs:ConfigureWhizbangInfrastructure_ConfiguresMessageDeduplicationEntityAsync</tests>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "Parameter retained for backward compatibility with generated code")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "S1172:Unused method parameters should be removed", Justification = "Parameter retained for backward compatibility with generated code")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "S2325:Methods and properties that don't access instance data should be static", Justification = "C# 14 extension member - cannot be static. SonarCloud doesn't recognize extension member syntax.")]
    public ModelBuilder ConfigureWhizbangInfrastructure(string? schema = null) {
      WhizbangInfrastructureModel.ConfigureInbox(modelBuilder);
      WhizbangInfrastructureModel.ConfigureOutbox(modelBuilder);
      WhizbangInfrastructureModel.ConfigureEventStore(modelBuilder);
      WhizbangInfrastructureModel.ConfigureServiceInstance(modelBuilder);
      WhizbangInfrastructureModel.ConfigureMessageDeduplication(modelBuilder);
      WhizbangInfrastructureModel.ConfigureMessageAssociations(modelBuilder);
      WhizbangInfrastructureModel.ConfigurePerspectiveCursors(modelBuilder);
      // upstream-workaround: dotnet/efcore#40026. The table functions a perspective row's converted scope is queried
      // through (#3297).
      Perspectives.PerspectiveScopeTables.Map(modelBuilder);
      return modelBuilder;
    }
  }
}

/// <summary>The entity configuration for each Whizbang infrastructure table.</summary>
static file class WhizbangInfrastructureModel {
  private const string COLUMN_TYPE_JSONB = "jsonb";
  private const string COLUMN_NAME_METADATA = "metadata";
  private const string COLUMN_NAME_STREAM_ID = "stream_id";

  // upstream-workaround: npgsql/efcore.pg#4213. A compiled model writes a property's sentinel as a code literal, which the Npgsql provider renders for a
  // JsonElement as JsonDocument.Parse(element.ToString()) (NpgsqlJsonTypeMapping.GenerateCodeLiteral, providers 10.0.0
  // and 11.0.0). The default sentinel of a required JsonElement, default(JsonElement), renders as JsonDocument.Parse(""),
  // which throws while the compiled model initializes and ends the process (#3327). JSON null renders the same way,
  // because JsonElement.ToString() is empty for null too; an empty object renders as JsonDocument.Parse("{}") and
  // parses. A sentinel only marks a value as unset for value generation and store defaults, which this property has
  // neither of, so what is stored and read is unchanged.
  private static readonly JsonElement _requiredJsonElementSentinel = JsonElement.Parse("{}");

  internal static void ConfigureInbox(ModelBuilder modelBuilder) {
    modelBuilder.Entity<InboxRecord>(entity => {
      // Schema is set via HasDefaultSchema() in generated code - do NOT pass schema here
      entity.ToTable("wh_inbox");
      entity.HasKey(e => e.MessageId);

      entity.Property(e => e.MessageId).HasColumnName("message_id").IsRequired();
      entity.Property(e => e.HandlerName).HasColumnName("handler_name").IsRequired();
      entity.Property(e => e.MessageType).HasColumnName("message_type").IsRequired();
      entity.Property(e => e.MessageData).HasColumnName("event_data").HasColumnType(COLUMN_TYPE_JSONB).IsRequired()
        .HasConversion(InfrastructureDocumentSerialization.ConverterFor<InboxMessageData>());
      entity.Property(e => e.Metadata).HasColumnName(COLUMN_NAME_METADATA).HasColumnType(COLUMN_TYPE_JSONB).IsRequired()
        .HasConversion(InfrastructureDocumentSerialization.ConverterFor<EnvelopeMetadata>());
      entity.Property(e => e.Scope).HasColumnName("scope").HasColumnType(COLUMN_TYPE_JSONB)
        .HasConversion(InfrastructureDocumentSerialization.OptionalConverterFor<PerspectiveScope>());
      entity.Property(e => e.ReceivedAt).HasColumnName("received_at").IsRequired();
      entity.Property(e => e.StreamId).HasColumnName(COLUMN_NAME_STREAM_ID);

      // 162: the work-state columns moved to wh_inbox_state, so this entity must stop claiming
      // them or the model describes a shape the database does not have. They are ignored rather
      // than removed from InboxRecord, which is a public type: the record still carries them for
      // callers that build one, and EF simply does not map them. Nothing queries this entity
      // through EF today (there is no DbSet<InboxRecord> and no Set<InboxRecord>() anywhere) so
      // this is a correctness repair to a declaration rather than a change to a live read path,
      // and it is made so the declaration cannot mislead the next reader.
      entity.Ignore(e => e.StatusFlags);
      entity.Ignore(e => e.Attempts);
      entity.Ignore(e => e.Error);
      entity.Ignore(e => e.ProcessedAt);
      entity.Ignore(e => e.InstanceId);
      entity.Ignore(e => e.LeaseExpiry);
      entity.Ignore(e => e.PartitionNumber);
      entity.Ignore(e => e.FailureReason);
      entity.Ignore(e => e.ScheduledFor);

      entity.HasIndex(e => e.ReceivedAt);
    });
  }

  internal static void ConfigureOutbox(ModelBuilder modelBuilder) {
    modelBuilder.Entity<OutboxRecord>(entity => {
      // Schema is set via HasDefaultSchema() in generated code - do NOT pass schema here
      entity.ToTable("wh_outbox");
      entity.HasKey(e => e.MessageId);

      entity.Property(e => e.MessageId).HasColumnName("message_id").IsRequired();
      entity.Property(e => e.Destination).HasColumnName("destination"); // Nullable for event-store-only mode
      entity.Property(e => e.MessageType).HasColumnName("message_type").IsRequired();
      entity.Property(e => e.MessageData).HasColumnName("event_data").HasColumnType(COLUMN_TYPE_JSONB).IsRequired()
        .HasConversion(InfrastructureDocumentSerialization.ConverterFor<OutboxMessageData>());
      entity.Property(e => e.Metadata).HasColumnName(COLUMN_NAME_METADATA).HasColumnType(COLUMN_TYPE_JSONB).IsRequired()
        .HasConversion(InfrastructureDocumentSerialization.ConverterFor<EnvelopeMetadata>());
      entity.Property(e => e.Scope).HasColumnName("scope").HasColumnType(COLUMN_TYPE_JSONB)
        .HasConversion(InfrastructureDocumentSerialization.OptionalConverterFor<PerspectiveScope>());
      entity.Property(e => e.StatusFlags).HasColumnName("status").IsRequired();
      entity.Property(e => e.Attempts).HasColumnName("attempts");
      entity.Property(e => e.Error).HasColumnName("error");
      entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
      entity.Property(e => e.PublishedAt).HasColumnName("published_at");
      entity.Property(e => e.ProcessedAt).HasColumnName("processed_at");
      entity.Property(e => e.InstanceId).HasColumnName("instance_id");
      entity.Property(e => e.LeaseExpiry).HasColumnName("lease_expiry");
      entity.Property(e => e.StreamId).HasColumnName(COLUMN_NAME_STREAM_ID);
      entity.Property(e => e.PartitionNumber).HasColumnName("partition_number");
      entity.Property(e => e.FailureReason).HasColumnName("failure_reason").IsRequired();
      entity.Property(e => e.ScheduledFor).HasColumnName("scheduled_for");

      entity.HasIndex(e => e.MessageId);
      entity.HasIndex(e => e.StatusFlags);
      entity.HasIndex(e => e.CreatedAt);
    });
  }

  internal static void ConfigureEventStore(ModelBuilder modelBuilder) {
    modelBuilder.Entity<EventStoreRecord>(entity => {
      // Schema is set via HasDefaultSchema() in generated code - do NOT pass schema here
      entity.ToTable("wh_event_store");
      entity.HasKey(e => e.Id);

      entity.Property(e => e.Id).HasColumnName("event_id");
      entity.Property(e => e.StreamId).HasColumnName(COLUMN_NAME_STREAM_ID).IsRequired();
      entity.Property(e => e.AggregateId).HasColumnName("aggregate_id").IsRequired();
      entity.Property(e => e.AggregateType).HasColumnName("aggregate_type").IsRequired();
      entity.Property(e => e.Version).HasColumnName("version").IsRequired();
      entity.Property(e => e.EventType).HasColumnName("event_type").IsRequired();
      // Full split (#13b4-3 / 078): the inline body COLUMNS ARE DROPPED — every body lives in
      // wh_event_body (EventBodyRecord). The CLR properties remain on the shared EventStoreRecord for
      // inline-body providers (SQLite/Dapper-SQLite) but are unmapped here.
      entity.Ignore(e => e.EventData);
      entity.Ignore(e => e.Metadata);
      // A value converter over the data source's own serializer options, the way the column was always read: a row the
      // Dapper driver, the event store functions or an earlier release wrote reads exactly as before, on any EF Core
      // patch (complex JSON did not: EF Core Relational 10.0.0 materializes its empty Extensions as null). A query
      // reads a member through StoredScopeMember (#3105).
      entity.Property(e => e.Scope).HasColumnName("scope").HasColumnType(COLUMN_TYPE_JSONB)
        .HasConversion(InfrastructureDocumentSerialization.OptionalConverterFor<PerspectiveScope>());
      entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
      // Slice 26.
      entity.Property(e => e.CommitSequence).HasColumnName("commit_sequence");
      entity.Property(e => e.OriginServiceId).HasColumnName("origin_service_id");
      entity.Property(e => e.OriginCommitSequence).HasColumnName("origin_commit_sequence");
      entity.Property(e => e.OriginStreamVersion).HasColumnName("origin_stream_version");   // 912 (#2800)

      entity.HasIndex(e => new { e.StreamId, e.Version }).IsUnique();  // Required for ON CONFLICT in _emit_event_store_chain
      entity.HasIndex(e => new { e.AggregateId, e.Version }).IsUnique();
      entity.HasIndex(e => e.StreamId);
      entity.HasIndex(e => e.CreatedAt);
    });

    // E1 #13b: the body half of the pointer/body split. Holds offloaded (payload, metadata) keyed by
    // event_id; readers resolve body-first with inline fallback. Created by migration 072.
    modelBuilder.Entity<EventBodyRecord>(entity => {
      entity.ToTable("wh_event_body");
      entity.HasKey(e => e.EventId);

      entity.Property(e => e.EventId).HasColumnName("event_id");
      entity.Property(e => e.EventData).HasColumnName("event_data").HasColumnType(COLUMN_TYPE_JSONB).IsRequired()
        .HasSentinel(_requiredJsonElementSentinel);
      entity.Property(e => e.Metadata).HasColumnName(COLUMN_NAME_METADATA).HasColumnType(COLUMN_TYPE_JSONB).IsRequired()
        .HasConversion(InfrastructureDocumentSerialization.ConverterFor<EnvelopeMetadata>());
    });
  }

  internal static void ConfigureServiceInstance(ModelBuilder modelBuilder) {
    modelBuilder.Entity<ServiceInstanceRecord>(entity => {
      // Schema is set via HasDefaultSchema() in generated code - do NOT pass schema here
      entity.ToTable("wh_service_instances");
      entity.HasKey(e => e.InstanceId);

      entity.Property(e => e.InstanceId).HasColumnName("instance_id").IsRequired();
      entity.Property(e => e.ServiceName).HasColumnName("service_name").IsRequired().HasMaxLength(200);
      entity.Property(e => e.HostName).HasColumnName("host_name").IsRequired().HasMaxLength(200);
      entity.Property(e => e.ProcessId).HasColumnName("process_id").IsRequired();
      entity.Property(e => e.StartedAt).HasColumnName("started_at").IsRequired();
      entity.Property(e => e.LastHeartbeatAt).HasColumnName("last_heartbeat_at").IsRequired();
      entity.Property(e => e.Metadata).HasColumnName(COLUMN_NAME_METADATA).HasColumnType(COLUMN_TYPE_JSONB)
        .HasConversion(InfrastructureDocumentSerialization.OptionalConverterFor<ServiceInstanceMetadata>());

      entity.HasIndex(e => new { e.ServiceName, e.LastHeartbeatAt });
      entity.HasIndex(e => e.LastHeartbeatAt);
    });
  }


  internal static void ConfigureMessageDeduplication(ModelBuilder modelBuilder) {
    modelBuilder.Entity<MessageDeduplicationRecord>(entity => {
      // Schema is set via HasDefaultSchema() in generated code - do NOT pass schema here
      entity.ToTable("wh_message_deduplication");
      entity.HasKey(e => e.MessageId);

      entity.Property(e => e.MessageId).HasColumnName("message_id").IsRequired();
      entity.Property(e => e.FirstSeenAt).HasColumnName("first_seen_at").IsRequired();

      entity.HasIndex(e => e.FirstSeenAt).HasDatabaseName("idx_message_dedup_first_seen");
    });
  }

  internal static void ConfigureMessageAssociations(ModelBuilder modelBuilder) {
    modelBuilder.Entity<MessageAssociationRecord>(entity => {
      // Schema is set via HasDefaultSchema() in generated code - do NOT pass schema here
      entity.ToTable("wh_message_associations");
      entity.HasKey(e => e.Id);

      entity.Property(e => e.Id).HasColumnName("id").IsRequired();
      entity.Property(e => e.MessageType).HasColumnName("message_type").IsRequired().HasMaxLength(500);
      entity.Property(e => e.AssociationType).HasColumnName("association_type").IsRequired().HasMaxLength(50);
      entity.Property(e => e.TargetName).HasColumnName("target_name").IsRequired().HasMaxLength(500);
      entity.Property(e => e.ServiceName).HasColumnName("service_name").IsRequired().HasMaxLength(500);
      entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
      entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();

      // Indexes
      entity.HasIndex(e => e.MessageType).HasDatabaseName("idx_message_associations_message_type");
      entity.HasIndex(e => e.AssociationType).HasDatabaseName("idx_message_associations_association_type");
      entity.HasIndex(e => e.TargetName).HasDatabaseName("idx_message_associations_target_name");
      entity.HasIndex(e => e.ServiceName).HasDatabaseName("idx_message_associations_service_name");
      entity.HasIndex(e => new { e.AssociationType, e.TargetName, e.ServiceName }).HasDatabaseName("idx_message_associations_target_lookup");
    });
  }

  internal static void ConfigurePerspectiveCursors(ModelBuilder modelBuilder) {
    modelBuilder.Entity<PerspectiveCursorRecord>(entity => {
      // Schema is set via HasDefaultSchema() in generated code - do NOT pass schema here
      entity.ToTable("wh_perspective_cursors");
      entity.HasKey(e => new { e.StreamId, e.PerspectiveName });

      entity.Property(e => e.StreamId).HasColumnName(COLUMN_NAME_STREAM_ID).IsRequired();
      entity.Property(e => e.PerspectiveName).HasColumnName("perspective_name").IsRequired().HasMaxLength(500);
      entity.Property(e => e.LastEventId).HasColumnName("last_event_id").IsRequired();
      entity.Property(e => e.Status).HasColumnName("status").IsRequired();
      entity.Property(e => e.ProcessedAt).HasColumnName("processed_at").IsRequired();
      entity.Property(e => e.Error).HasColumnName("error");

      // Indexes
      entity.HasIndex(e => e.Status).HasDatabaseName("idx_perspective_cursors_status");
      entity.HasIndex(e => e.ProcessedAt).HasDatabaseName("idx_perspective_cursors_processed_at");
    });
  }
}
