// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Addressing;

namespace Whizbang.Core.Tests.Addressing;

/// <summary>
/// #2847: the stamped metadata a publish hands the transport is the destination's own metadata with the stamps laid
/// over it, read through without copying either: the publish path allocates one small view, not a dictionary.
/// </summary>
public class StampedMetadataTests {
  private static readonly JsonElement _true = JsonElement.Parse("true");
  private static readonly JsonElement _stream = JsonElement.Parse("\"s-1\"");

  private static StampedMetadata _view() => new(
    new Dictionary<string, JsonElement> { ["StreamId"] = _stream, ["whizbang.addressed"] = JsonElement.Parse("false") },
    new Dictionary<string, JsonElement> { ["whizbang.addressed"] = _true, ["whizbang.to.billing"] = _true });

  [Test]
  public async Task AView_ReadsTheMetadataAndTheStamps_TheStampWinningAKeyBothHaveAsync() {
    var view = _view();

    await Assert.That(view.Count).IsEqualTo(3);
    await Assert.That(view["StreamId"].GetString()).IsEqualTo("s-1");
    await Assert.That(view["whizbang.addressed"].ValueKind).IsEqualTo(JsonValueKind.True);
    await Assert.That(view.ContainsKey("whizbang.to.billing")).IsTrue();
    await Assert.That(view.ContainsKey("StreamId")).IsTrue();
    await Assert.That(view.ContainsKey("missing")).IsFalse();
    await Assert.That(view.TryGetValue("missing", out _)).IsFalse();
    await Assert.That(() => view["missing"]).Throws<KeyNotFoundException>();
    await Assert.That(view.Keys).IsEquivalentTo(["StreamId", "whizbang.addressed", "whizbang.to.billing"]);
    await Assert.That(view.Values.Count(v => v.ValueKind == JsonValueKind.True)).IsEqualTo(2);
    await Assert.That(view.ToDictionary(p => p.Key, p => p.Value.ValueKind)["whizbang.addressed"]).IsEqualTo(JsonValueKind.True);
  }

  [Test]
  public async Task TheNonGenericEnumerator_YieldsEveryPairAsync() {
    var count = 0;
    foreach (var _ in (IEnumerable)_view()) {
      count++;
    }

    await Assert.That(count).IsEqualTo(3);
  }
}
