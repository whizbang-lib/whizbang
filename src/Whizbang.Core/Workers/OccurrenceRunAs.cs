// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.Temporal;

namespace Whizbang.Core.Workers;

/// <summary>
/// Gives an occurrence the temporal engine fired the security context it runs under (#3018): the principal its schedule
/// names (<see cref="ScheduleDefinition.AuthorityPrincipalId"/>) as the user, in the tenant of the scope the schedule was
/// created with (<see cref="ScheduleDefinition.ScopeJson"/>), or, for a schedule that runs as the system
/// (<see cref="ScheduleRunAs.SystemForAllTenants"/>, #3412), the system for all tenants: the context a publish made with
/// <c>AsSystem().ForAllTenants()</c> carries. The engine writes an occurrence into the outbox with no hops, and a
/// message's scope travels on its hops, so without this an occurrence reached its receptor as a message from no one. The
/// scope is added as one hop before the receptors are invoked or the row is sent, so the receptor, and everything it
/// dispatches, sees it as it sees any caller's.
/// </summary>
/// <remarks>
/// <para>
/// A schedule stored with no principal that does not run as the system gets no scope: it runs as no one, and the
/// service's message security decides, as it does for any message with no caller. The claims snapshot
/// (<see cref="ScheduleDefinition.AuthorityClaimsJson"/>) is the application's own shape, so it is not turned into roles
/// or permissions here; the pre-fire hook (<see cref="IScheduleFireHook"/>) receives it and decides what the principal
/// may still do.
/// </para>
/// <para>
/// An occurrence with a destination (<see cref="ScheduleDefinition.Destination"/>, #3412) is sent over the transport,
/// and a receiver reads the stream of a message from its first hop, so its hop also names the schedule's stream, with or
/// without a scope. An occurrence the drain delivers here carries its scope and nothing else, as before.
/// </para>
/// </remarks>
/// <docs>fundamentals/temporal/temporal-engine#the-principal-an-occurrence-runs-as</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.Occurrence.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/OccurrenceRunAsTests.cs</tests>
internal static class OccurrenceRunAs {
  private const string TENANT_KEY = "TenantId";
  private const string SYSTEM_PRINCIPAL = "SYSTEM";

  /// <summary>
  /// Adds the run-as scope to <paramref name="work"/>'s envelope when it is a schedule occurrence that names a
  /// principal or runs as the system, and its stream when it is one that is sent; any other message is left as it is.
  /// </summary>
  /// <param name="work">The outbox row.</param>
  /// <param name="scopeJson">The row's stored scope (the schedule's), or <see langword="null"/>.</param>
  internal static void Apply(OutboxWork work, string? scopeJson) {
    if (!ScheduleOccurrencePublishGate.TryReadOccurrence(work.MetadataJson, work.MessageId, work.MessageType, out var occurrence)) {
      return;
    }
    var scope = _scopeOf(occurrence, scopeJson);
    // #3412: an occurrence with a destination is sent, and a receiver reads a message's stream from its first hop.
    var stream = string.IsNullOrEmpty(work.Destination) ? null : work.StreamId;
    if (scope is null && stream is null) {
      return;
    }
    work.Envelope.AddHop(new MessageHop {
      ServiceInstance = ServiceInstanceInfo.Unknown,
      Scope = scope,
      Metadata = stream is { } streamId ? StreamIdentity.HopMetadata(streamId) : null,
    });
  }

  // The scope the occurrence runs under: the system's for all tenants, its principal's in its schedule's tenant, or none.
  private static ScopeDelta? _scopeOf(ScheduleFireContext occurrence, string? scopeJson) {
    if (occurrence.RunAs == ScheduleRunAs.SystemForAllTenants) {
      // What a publish made with AsSystem().ForAllTenants() carries (SystemDispatcherBuilder).
      return ScopeDelta.FromPerspectiveScope(new PerspectiveScope { UserId = SYSTEM_PRINCIPAL, TenantId = TenantConstants.AllTenants });
    }
    return occurrence.AuthorityPrincipalId == Guid.Empty
      ? null
      : ScopeDelta.FromPerspectiveScope(new PerspectiveScope {
        UserId = occurrence.AuthorityPrincipalId.ToString(),
        TenantId = _tenantOf(scopeJson),
      });
  }

  // The tenant the schedule's scope names, or none when it names none or cannot be read.
  private static string? _tenantOf(string? scopeJson) {
    if (string.IsNullOrWhiteSpace(scopeJson)) {
      return null;
    }
    try {
      using var document = JsonDocument.Parse(scopeJson);
      return document.RootElement.ValueKind == JsonValueKind.Object
        && document.RootElement.TryGetProperty(TENANT_KEY, out var tenant) && tenant.ValueKind == JsonValueKind.String
        ? tenant.GetString()
        : null;
    } catch (JsonException) {
      // A scope that does not read names no tenant; the occurrence still runs as its principal.
      return null;
    }
  }
}
