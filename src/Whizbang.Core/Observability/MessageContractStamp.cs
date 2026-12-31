// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Serialization;

namespace Whizbang.Core.Observability;

/// <summary>
/// Which version of which message a payload was written as, carried beside the payload on the wire and in stored metadata
/// (<c>"cv"</c>). It describes the payload it is next to: a payload serialized here has this service's version, one kept as
/// its sender wrote it has the sender's.
/// </summary>
/// <remarks>
/// Without one, the version is unknown, not 1. A message at version 1 that is named after its type carries none, and so does
/// one stored by a service whose library was too old to know the member.
/// </remarks>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <tests>tests/Whizbang.Core.Tests/Observability/EnvelopeContractWireTests.cs</tests>
public sealed record MessageContractStamp {
  /// <summary>The message's key, or null when that is the payload's type name.</summary>
  [JsonPropertyName("k")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public string? Key { get; init; }

  /// <summary>The version.</summary>
  [JsonPropertyName("v")]
  public int Version { get; init; }
}
