// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The envelope an orphaned event is replayed with says which version of which message its payload was written as, when
/// the stored metadata does: a replayed stage reads the payload as that version. An event stored without metadata, or
/// with metadata that has no stamp, replays with none.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/OrphanedLifecycleEventsSql.cs</code-under-test>
[Category("Shard4")]
public class OrphanedLifecycleEnvelopeContractTests {
  private static Whizbang.Core.Observability.MessageEnvelope<System.Text.Json.JsonElement> _envelope(string? metadata) =>
    OrphanedLifecycleEventsSql.ToEnvelope(
      (Guid)TrackedGuid.New(), "{\"name\":\"stored\"}", scope: null, metadata, JsonContextRegistry.CreateCombinedOptions(),
      static unreadable => throw unreadable);

  [Test]
  public async Task ToEnvelope_MetadataWithAContractStamp_CarriesItOnTheEnvelopeAsync() {
    var envelope = _envelope("{\"cv\":{\"k\":\"orders/placed\",\"v\":3},\"other\":1}");

    await Assert.That(envelope.Contract).IsNotNull();
    await Assert.That(envelope.Contract!.Key).IsEqualTo("orders/placed");
    await Assert.That(envelope.Contract.Version).IsEqualTo(3);
    await Assert.That(envelope.Payload.GetProperty("name").GetString()).IsEqualTo("stored");
  }

  [Test]
  [Arguments(null)]
  [Arguments("")]
  [Arguments("{\"other\":1}")]
  public async Task ToEnvelope_NoMetadata_OrMetadataWithoutAStamp_HasNoContractAsync(string? metadata) {
    var envelope = _envelope(metadata);

    await Assert.That(envelope.Contract).IsNull()
      .Because("without a stamp the version is unknown, and an empty text is no JSON to look for one in");
    await Assert.That(envelope.Payload.GetProperty("name").GetString()).IsEqualTo("stored");
  }
}
