// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #3054: <see cref="IntegrityManifest.UncomparableStreamIds"/> is optional on the wire. It round-trips, and an answer from
/// an origin that predates it reads back with none, so a newer consumer compares every stream of it, as before.
/// </summary>
/// <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
[Category("Messaging")]
public class UncomparableStreamIdsWireTests {
  [Test]
  public async Task UncomparableStreamIds_RoundTripsOnTheWire_AndIsAbsentFromAnOlderOriginsAnswerAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var typeInfo = options.GetTypeInfo(typeof(IntegrityManifest));
    var id = Guid.Parse("0193e7a0-0000-7000-8000-000000000001");
    var stream = Guid.Parse("0193e7a0-0000-7000-8000-000000000002");
    IntegrityManifest answer(IReadOnlyList<Guid>? uncomparable) =>
      new() { ManifestStreamId = id, OriginServiceId = id, OriginServiceName = "o", UncomparableStreamIds = uncomparable };

    var read = (IntegrityManifest)JsonSerializer.Deserialize(JsonSerializer.Serialize(answer([stream]), typeInfo), typeInfo)!;
    var olderNode = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(answer(null), typeInfo))!.AsObject();
    _ = olderNode.Remove("UncomparableStreamIds");
    _ = olderNode.Remove("uncomparableStreamIds");
    var olderJson = olderNode.ToJsonString();
    var older = (IntegrityManifest)JsonSerializer.Deserialize(olderJson, typeInfo)!;

    await Assert.That(read.UncomparableStreamIds).IsEquivalentTo([stream]);
    await Assert.That(olderJson).DoesNotContain("ncomparableStreamIds").Because("precondition: the answer of an origin that predates the field");
    await Assert.That(older.UncomparableStreamIds).IsNull().Because("an older origin's answer names nothing, and the consumer compares every stream");
  }
}
