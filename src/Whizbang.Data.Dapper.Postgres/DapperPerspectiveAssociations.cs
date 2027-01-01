// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Dapper.Postgres;

internal sealed record DapperAssociationBatch(
  string ServiceName,
  string LedgerKey,
  string ContentHash,
  string JsonPayload);

/// <summary>
/// Builds canonical <c>wh_message_associations</c> reconciliation payloads and hashes for the Dapper driver (#3021),
/// matching the EF Core driver's perspective, no-rewind-floor, collective routing, and fan-out entries.
/// </summary>
/// <docs>fundamentals/perspectives/registry</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPerspectiveAssociationTests.cs</tests>
internal static class DapperPerspectiveAssociations {
  internal static IReadOnlyList<DapperAssociationBatch> BuildBatches(
      IPerspectiveRunnerRegistry? registry,
      IServiceProvider? services,
      IServiceInstanceProvider? instance) {
    var perspectives = registry?.GetRegisteredPerspectives() ?? [];
    var handledCollective = ConsumedMessageTypes.HandledCollectiveEventTypes(services);
    IReadOnlyList<string> fanOutEventTypes = services is null
      ? []
      : [.. services.GetPerspectiveFanOutEntries().Select(static e => TypeNameFormatter.Format(e.EventType))];

    var hasCollectiveOrFanOut = handledCollective is { Count: > 0 } || fanOutEventTypes.Count > 0;
    if (perspectives.Count == 0 && !hasCollectiveOrFanOut) {
      return [];
    }

    var fallbackService = !string.IsNullOrWhiteSpace(instance?.ServiceName) ? instance.ServiceName : "Whizbang";
    var groups = perspectives
      .GroupBy(p => !string.IsNullOrWhiteSpace(p.ServiceName) ? p.ServiceName : fallbackService, StringComparer.Ordinal)
      .OrderBy(g => g.Key, StringComparer.Ordinal)
      .Select(g => (ServiceName: g.Key, Perspectives: (IReadOnlyList<PerspectiveRegistrationInfo>)[.. g]))
      .ToList();

    if (groups.Count == 0 && !string.IsNullOrWhiteSpace(instance?.ServiceName)) {
      groups.Add((instance.ServiceName, []));
    }

    var renamed = RenamedTypeAssociations.From(
      (IMessageTypeCatalog?)services?.GetService(typeof(IMessageTypeCatalog)), (MessageUpcasterPipeline?)services?.GetService(typeof(MessageUpcasterPipeline)));
    var batches = new List<DapperAssociationBatch>(groups.Count);
    foreach (var (serviceName, servicePerspectives) in groups) {
      batches.Add(_buildBatch(serviceName, servicePerspectives, handledCollective, fanOutEventTypes, renamed));
    }
    return batches;
  }

  private static DapperAssociationBatch _buildBatch(
      string serviceName,
      IReadOnlyList<PerspectiveRegistrationInfo> perspectives,
      IReadOnlyList<string>? collectiveEventTypes,
      IReadOnlyList<string> fanOutEventTypes,
      IReadOnlyList<RenamedMessageType> renamed) {
    var pairs = perspectives
      .SelectMany(p => p.EventTypes.Select(e => (MessageType: e, TargetName: p.ClrTypeName)))
      .Distinct()
      .OrderBy(p => p.TargetName, StringComparer.Ordinal)
      .ThenBy(p => p.MessageType, StringComparer.Ordinal)
      .ToList();

    var noFloorPerspectives = perspectives
      .Where(static p => p.KeepsNoRewindFloor)
      .Select(static p => p.ClrTypeName)
      .Distinct(StringComparer.Ordinal)
      .OrderBy(static n => n, StringComparer.Ordinal)
      .ToList();

    var canonical = new StringBuilder();
    foreach (var (messageType, targetName) in pairs) {
      canonical.Append(messageType).Append("|perspective|").Append(targetName).Append('|').Append(serviceName).Append('\n');
    }
    foreach (var clrTypeName in noFloorPerspectives) {
      canonical.Append(clrTypeName).Append('|').Append(EphemeralRewindFloor.NO_FLOOR_ASSOCIATION_TYPE)
        .Append('|').Append(clrTypeName).Append('|').Append(serviceName).Append('\n');
    }

    var perspectiveHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
    var combinedHash = RenamedTypeAssociations.HashWithFormerNames(
      CollectiveRoutingAssociations.AssociationsHash(perspectiveHash, collectiveEventTypes, fanOutEventTypes), renamed);

    var entries = new StringBuilder();
    var encodedService = JsonEncodedText.Encode(serviceName).ToString();
    var first = true;

    void appendEntry(ReadOnlySpan<char> jsonWithoutLeadingComma) {
      if (!first) {
        entries.Append(',');
      }
      first = false;
      entries.Append(jsonWithoutLeadingComma);
    }

    foreach (var (messageType, targetName) in pairs) {
      var obj = string.Concat(
        "{\"MessageType\":\"", JsonEncodedText.Encode(messageType).ToString(),
        "\",\"AssociationType\":\"perspective\",\"TargetName\":\"", JsonEncodedText.Encode(targetName).ToString(),
        "\",\"ServiceName\":\"", encodedService, "\"}");
      appendEntry(obj);
    }

    foreach (var clrTypeName in noFloorPerspectives) {
      var noFloor = EphemeralRewindFloor.NoFloorAssociationEntryJson(clrTypeName, serviceName);
      appendEntry(noFloor.AsSpan(1));
    }

    var collectiveJson = CollectiveRoutingAssociations.AssociationEntriesJson(collectiveEventTypes, serviceName, fanOutEventTypes);
    if (!string.IsNullOrEmpty(collectiveJson)) {
      appendEntry(collectiveJson.AsSpan(1));
    }

    var jsonPayload = RenamedTypeAssociations.WithFormerNames($"[{entries}]", renamed);
    return new DapperAssociationBatch(serviceName, $"associations:{serviceName}", combinedHash, jsonPayload);
  }
}
