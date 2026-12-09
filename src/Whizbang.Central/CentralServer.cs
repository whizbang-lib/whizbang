// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Whizbang.Central.Client;
using Whizbang.Core.DataProtection;
using Whizbang.Core.OperatingMode;

namespace Whizbang.Central;

/// <summary>What the central service's endpoints work with, resolved once.</summary>
internal sealed class CentralServer {
  internal required ICentralDirectory Directory { get; init; }

  internal required CentralTokenService Tokens { get; init; }

  internal required CentralSigningKeys SigningKeys { get; init; }

  /// <summary>The key store in process: the key database, behind the hosting service's own cache when it hosts the role.</summary>
  internal required ISubjectKeyStore Store { get; init; }

  /// <summary>The audited destroy, which appends to the erasure feed in the same transaction.</summary>
  internal required ICentralKeyDestroyer Destroyer { get; init; }

  internal required CentralMetrics Metrics { get; init; }

  /// <summary>
  /// The operating state (registered with the central service's infrastructure clients): a destroy is a write, and follows
  /// the mode's rule for writes.
  /// </summary>
  internal required IOperatingState OperatingState { get; init; }

  internal required ILogger Logger { get; init; }
}

/// <summary>One destroy audit record on the enrollment endpoint.</summary>
internal sealed record DestroyRecordWire(
  long Id, string Caller, string Identity, JsonElement Selector, DateTimeOffset RequestedAt, IReadOnlyList<KeyRefWire>? Removed,
  DateTimeOffset? CompletedAt, long? ErasureSequence);

[JsonSourceGenerationOptions(WriteIndented = false, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
  DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(List<DestroyRecordWire>))]
internal sealed partial class CentralServerJsonContext : JsonSerializerContext;
