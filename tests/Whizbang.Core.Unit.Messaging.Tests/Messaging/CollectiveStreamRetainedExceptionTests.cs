// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// A purge refused because an apply of a collective still needs its stream (#3028 D8): the refusal names each apply, its
/// collective, handler, tenant and stream, and why it still needs the payload, and tells the operator how to force it.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#a-collective-stream-keeps-its-history</docs>
public class CollectiveStreamRetainedExceptionTests {
  private static readonly Guid _stream = Guid.Parse("00000000-0000-0000-0000-00000000000a");
  private static readonly Guid _collective = Guid.Parse("00000000-0000-0000-0000-00000000000b");

  [Test]
  public async Task TheRefusal_NamesEachApply_WhyItNeedsTheStream_AndHowToForceItAsync() {
    CollectiveStreamDependent[] dependents = [
      new(_stream, 7, _collective, "H.Bonus:M", "tenant-a", HoldsStamps: true, Awaited: true, Unfinished: true),
      new(_stream, 8, _collective, "H.Reset:M", Tenant: null, HoldsStamps: false, Awaited: false, Unfinished: true),
    ];

    var refused = new CollectiveStreamRetainedException(dependents);

    await Assert.That(refused).IsAssignableTo<InvalidOperationException>();
    await Assert.That(refused.Dependents).IsEquivalentTo(dependents);
    await Assert.That(refused.Message).Contains("2 apply(ies)");
    await Assert.That(refused.Message).Contains("ForceCollectiveLoss");
    await Assert.That(refused.Message).Contains(
      $"apply 7 of collective {_collective} (H.Bonus:M, tenant tenant-a) on stream {_stream}: holds stamps, awaited by an absent record, unfinished");
    await Assert.That(refused.Message).Contains($"apply 8 of collective {_collective} (H.Reset:M) on stream {_stream}: unfinished");
  }

  [Test]
  public async Task TheStandardConstructors_CarryTheirMessage_AndNameNoApplyAsync() {
    var inner = new InvalidOperationException("cause");

    await Assert.That(new CollectiveStreamRetainedException().Message).Contains("still needs it");
    await Assert.That(new CollectiveStreamRetainedException("refused").Message).IsEqualTo("refused");
    await Assert.That(new CollectiveStreamRetainedException("refused", inner).InnerException).IsSameReferenceAs(inner);
    await Assert.That(new CollectiveStreamRetainedException().Dependents).IsEmpty();
    await Assert.That(() => new CollectiveStreamRetainedException((IReadOnlyList<CollectiveStreamDependent>)null!))
      .Throws<ArgumentNullException>();
  }
}
