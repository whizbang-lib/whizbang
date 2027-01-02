// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Generated;
using Whizbang.Core.Messaging;
using Whizbang.Core.Registry;
using Whizbang.Core.Serialization;
using Whizbang.Core.Tests.Helpers;

namespace Whizbang.Core.Tests.Generated;

/// <summary>
/// The receive gate and the inbox workers ask what consumes a message by the name it was sent with. A service not yet
/// released since a rename sends the former name; every answer for it is the answer for the type it became.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/WhizbangReceptorRegistryQueryAdapter.cs</code-under-test>
[NotInParallel("ReceptorRegistryQueryAggregation")]
public class WhizbangReceptorRegistryQueryFormerNameTests {
  private const LifecycleStage STAGE = LifecycleStage.PreInboxInline;
  private const string FORMER = "Legacy.Contracts.ConsumedBeforeTheRename, Legacy.Contracts";
  private const string FORMER_VERSIONED = FORMER + ", Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
  private const string FORMER_UNCONSUMED = "Legacy.Contracts.UnconsumedBeforeTheRename, Legacy.Contracts";
  private const string NEVER_REGISTERED = "Legacy.Contracts.NeverAnyonesName, Legacy.Contracts";

  private sealed record Consumed;
  private sealed record Unconsumed;

  private static readonly string _wire = TypeNameFormatter.Format(typeof(Consumed));
  private static readonly string _display = WhizbangReceptorRegistryQuery.NormalizeTypeName(_wire);

  [Before(Class)]
  public static void RegisterTheFormerNames() {
    var resolver = JsonContextRegistry.CreateCombinedOptions().TypeInfoResolver!;
    JsonContextRegistry.RegisterTypeName(FORMER, typeof(Consumed), resolver);
    JsonContextRegistry.RegisterTypeName(FORMER_UNCONSUMED, typeof(Unconsumed), resolver);
  }

  [Before(Test)]
  public void OnlyTheConsumedType() {
    AssemblyRegistry<ReceptorRegistryContribution>.ClearForTesting();
    WhizbangReceptorRegistryQuery.ClearCacheForTesting();
    AssemblyRegistry<ReceptorRegistryContribution>.Register(new ReceptorRegistryContribution {
      AnyConsumerTypes = [_display],
      InboxHandlerTypes = [_display],
      StageTypes = new Dictionary<LifecycleStage, IReadOnlyCollection<string>> { [STAGE] = [_display] },
      ConsumedMessages = [new ConsumedMessageInfo(_wire, IsEvent: true)],
    });
  }

  [After(Test)]
  public void Restore() => GeneratedRegistrations.RestoreReceptors();

  [Test]
  [Arguments(FORMER)]
  [Arguments(FORMER_VERSIONED)]
  public async Task AFormerName_IsAnsweredAsTheTypeItBecameAsync(string former) {
    var sut = new WhizbangReceptorRegistryQueryAdapter(NullReceptorRegistry.Instance);

    using (Assert.Multiple()) {
      await Assert.That(sut.HasAnyConsumer(former)).IsTrue().Because("the receive gate discards what this answers false for");
      await Assert.That(sut.HasAnyConsumer(EnvelopeTypeNameHelper.Format(former))).IsTrue().Because("transports ask by the envelope's name");
      await Assert.That(sut.HasInboxHandler(former)).IsTrue();
      await Assert.That(sut.HasReceptors(STAGE, former)).IsTrue().Because("a stage's receptors are skipped when this answers false");
      await Assert.That(sut.HasReceptors(LifecycleStage.PostInboxInline, former)).IsFalse().Because("no receptor is declared for that stage");
      await Assert.That(sut.FindConsumedMessage(former)).IsEqualTo(new ConsumedMessageInfo(_wire, IsEvent: true));
    }
  }

  [Test]
  [Arguments(FORMER_UNCONSUMED)]
  [Arguments(NEVER_REGISTERED)]
  public async Task ANameNothingHereConsumes_IsStillAnsweredNoAsync(string name) {
    var sut = new WhizbangReceptorRegistryQueryAdapter(NullReceptorRegistry.Instance);

    using (Assert.Multiple()) {
      await Assert.That(sut.HasAnyConsumer(name)).IsFalse().Because("a rename makes a name known, not wanted");
      await Assert.That(sut.HasInboxHandler(name)).IsFalse();
      await Assert.That(sut.HasReceptors(STAGE, name)).IsFalse();
      await Assert.That(sut.FindConsumedMessage(name)).IsNull();
    }
  }
}
