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
internal sealed class CentralServer(
    ICentralDirectory directory, CentralTokenService tokens, CentralSigningKeys signingKeys, ISubjectKeyStore store, CentralMetrics metrics,
    IOperatingState operatingState, ILogger logger) {
  internal ICentralDirectory Directory { get; } = directory;

  internal CentralTokenService Tokens { get; } = tokens;

  internal CentralSigningKeys SigningKeys { get; } = signingKeys;

  /// <summary>The key store in process: the key database, behind the hosting service's own cache when it hosts the role.</summary>
  internal ISubjectKeyStore Store { get; } = store;

  internal CentralMetrics Metrics { get; } = metrics;

  /// <summary>
  /// The operating state (registered with the central service's infrastructure clients): a destroy is a write, and follows
  /// the mode's rule for writes.
  /// </summary>
  internal IOperatingState OperatingState { get; } = operatingState;

  internal ILogger Logger { get; } = logger;
}

/// <summary>One destroy audit record on the enrollment endpoint.</summary>
internal sealed record DestroyRecordWire(
  long Id, string Caller, string Identity, JsonElement Selector, DateTimeOffset RequestedAt, IReadOnlyList<KeyRefWire>? Removed,
  DateTimeOffset? CompletedAt);

[JsonSourceGenerationOptions(WriteIndented = false, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
  DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(List<DestroyRecordWire>))]
internal sealed partial class CentralServerJsonContext : JsonSerializerContext;
