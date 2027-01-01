// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// #3478: what an instance's perspectives read, as pairs and as the digest its heartbeat announces. Two instances announce
/// the same digest exactly when they read the same pairs, whatever order or form their registries list them in.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveReads.cs</code-under-test>
[Category("Unit")]
public class PerspectiveReadsTests {
  [Test]
  public async Task Pairs_AreEachOnce_Normalized_AndInOrderAsync() {
    var registry = new Registry(("P.B", ["E.Two, E", "E.One, E, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null", "E.One, E"]), ("P.A", ["E.Two, E"]));

    await Assert.That(PerspectiveReads.PairsOf(registry).SequenceEqual([("P.A", "E.Two, E"), ("P.B", "E.One, E"), ("P.B", "E.Two, E")])).IsTrue();
  }

  [Test]
  public async Task Digest_IsTheSameForTheSamePairs_AndAnotherForAnyOtherAsync() {
    var one = PerspectiveReads.DigestOf(new Registry(("P.A", ["E.One, E", "E.Two, E"]), ("P.B", ["E.One, E"])));
    var reordered = PerspectiveReads.DigestOf(new Registry(("P.B", ["E.One, E"]), ("P.A", ["E.Two, E", "E.One, E"])));
    var oneMore = PerspectiveReads.DigestOf(new Registry(("P.A", ["E.One, E", "E.Two, E"]), ("P.B", ["E.One, E", "E.Two, E"])));

    await Assert.That(reordered).IsEqualTo(one);
    await Assert.That(oneMore).IsNotEqualTo(one);
  }

  [Test]
  public async Task Digest_IsComputedOncePerRegistryAsync() {
    var registry = new Registry(("P.A", ["E.One, E"]));

    var first = PerspectiveReads.DigestOf(registry);
    var second = PerspectiveReads.DigestOf(registry);

    await Assert.That(second).IsEqualTo(first);
    await Assert.That(registry.Reads).IsEqualTo(1).Because("every heartbeat asks for it");
  }

  [Test]
  public async Task AHostWithoutPerspectives_HasNoDigest_AndNoPairsToAskForAsync() {
    await Assert.That(PerspectiveReads.DigestOf(null)).IsNull();
    await Assert.That(() => PerspectiveReads.PairsOf(null!)).Throws<ArgumentNullException>();
  }

  private sealed class Registry(params (string Perspective, string[] Events)[] perspectives) : IPerspectiveRunnerRegistry {
    public int Reads { get; private set; }
    public IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) => null;
    public IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives() {
      Reads++;
      return [.. perspectives.Select(p => new PerspectiveRegistrationInfo(p.Perspective, p.Perspective, "M", p.Events))];
    }
    public IReadOnlyList<Type> GetEventTypes() => [];
    public IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors { get; } = new HashSet<LifecycleStage>();
  }
}
