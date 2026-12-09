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
/// #2962: a position ask carries every event the asker holds under the composite prefix of each asked event the origin
/// answered unknown, and stays readable across a rolling deploy: an origin that predates the field reads a newer ask, and a
/// newer origin reads an ask without it.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/OriginPositions.cs</code-under-test>
[Category("Unit")]
public class RequestOriginPositionsWireTests {
  private static readonly Guid _a = Guid.Parse("01939a1b-2c3d-7e4f-8a5b-000000000001");
  private static readonly Guid _b = Guid.Parse("01939a1b-2c3d-7e4f-8a5b-000000000002");

  [Test]
  public async Task HeldUnderAskedPrefixes_RoundTripOnTheWireAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var request = new RequestOriginPositions {
      RequesterService = "consumer-svc",
      Topic = "consumer.inbox",
      EventIds = [_a, _b],
      HeldUnderAskedPrefixes = [new(_a, "App.Contracts.Placed, App.Contracts"), new(_b, "App.Contracts.Shipped, App.Contracts")],
    };

    var json = JsonSerializer.Serialize(request, options.GetTypeInfo(typeof(RequestOriginPositions)));
    var read = (RequestOriginPositions)JsonSerializer.Deserialize(json, options.GetTypeInfo(typeof(RequestOriginPositions)))!;

    await Assert.That(read.HeldUnderAskedPrefixes).IsEquivalentTo(
      [new HeldEvent(_a, "App.Contracts.Placed, App.Contracts"), new HeldEvent(_b, "App.Contracts.Shipped, App.Contracts")]);
  }

  [Test]
  public async Task AnAskWithoutTheField_ReadsAsNoTypes_AndAnAskWithAFieldThisBuildDoesNotKnow_StillReadsAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var info = options.GetTypeInfo(typeof(RequestOriginPositions));
    var older = $$"""{"RequesterService":"consumer-svc","Topic":"consumer.inbox","EventIds":["{{_a}}"]}""";
    var newer = $$"""{"RequesterService":"consumer-svc","Topic":"consumer.inbox","EventIds":["{{_a}}"],"AFieldOfALaterBuild":[{"X":1}]}""";

    var fromOlder = (RequestOriginPositions)JsonSerializer.Deserialize(older, info)!;
    var fromNewer = (RequestOriginPositions)JsonSerializer.Deserialize(newer, info)!;

    await Assert.That(fromOlder.HeldUnderAskedPrefixes).IsNull()
      .Because("an asker that predates the field sends no held set; the origin answers as before");
    await Assert.That(fromNewer.EventIds).IsEquivalentTo([_a])
      .Because("an origin that predates a field ignores it, as one that predates HeldUnderAskedPrefixes ignores that");
  }
}
