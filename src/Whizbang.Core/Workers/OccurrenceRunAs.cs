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
/// created with (<see cref="ScheduleDefinition.ScopeJson"/>). The engine writes an occurrence into the outbox with no
/// hops, and a message's scope travels on its hops, so without this an occurrence reached its receptor as a message
/// from no one. The scope is added as one hop before the receptors are invoked, so the receptor, and everything it
/// dispatches, sees it as it sees any caller's.
/// </summary>
/// <remarks>
/// A schedule stored with no principal gets no hop: it runs as no one, and the service's message security decides, as it
/// does for any message with no caller. The claims snapshot (<see cref="ScheduleDefinition.AuthorityClaimsJson"/>) is
/// the application's own shape, so it is not turned into roles or permissions here; the pre-fire hook
/// (<see cref="IScheduleFireHook"/>) receives it and decides what the principal may still do.
/// </remarks>
/// <docs>fundamentals/temporal/temporal-engine#the-principal-an-occurrence-runs-as</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.Occurrence.cs</tests>
internal static class OccurrenceRunAs {
  private const string TENANT_KEY = "TenantId";

  /// <summary>
  /// Adds the run-as scope to <paramref name="work"/>'s envelope when it is a schedule occurrence that names a
  /// principal; any other message is left as it is.
  /// </summary>
  /// <param name="work">The outbox row.</param>
  /// <param name="scopeJson">The row's stored scope (the schedule's), or <see langword="null"/>.</param>
  internal static void Apply(OutboxWork work, string? scopeJson) {
    if (!ScheduleOccurrencePublishGate.TryReadOccurrence(work.MetadataJson, work.MessageId, work.MessageType, out var occurrence)
        || occurrence.AuthorityPrincipalId == Guid.Empty) {
      return;
    }
    var scope = ScopeDelta.FromPerspectiveScope(new PerspectiveScope {
      UserId = occurrence.AuthorityPrincipalId.ToString(),
      TenantId = _tenantOf(scopeJson),
    });
    work.Envelope.AddHop(new MessageHop { ServiceInstance = ServiceInstanceInfo.Unknown, Scope = scope });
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
