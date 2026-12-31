// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Temporal;

namespace Whizbang.Core.Tests.Temporal;

/// <summary>
/// #3282: a schedule's occurrences are ephemeral when their event type is, read by the type's name because that is all a
/// schedule holds, or when the definition says so for a type that has no mode of its own (a command).
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#ephemeral-occurrences</docs>
/// <code-under-test>src/Whizbang.Core/Temporal/ScheduledEventMode.cs</code-under-test>
[Category("Unit")]
public class ScheduledEventModeTests {
  private sealed record Presence : IEvent;
  private sealed record Tick : IEvent;
  private sealed record Fact : IEvent;
  private sealed record KeptWhole : IEvent;

  [Test]
  public async Task AnEphemeralEventType_MakesItsOccurrencesEphemeral_ByItsStoredNameAsync() {
    await Assert.That(ScheduledEventMode.Of(_of(TypeNameFormatter.Format(typeof(Tick))), _resolver())).IsEqualTo((EventFlags.Ephemeral, (int?)null))
      .Because("a type that ends once consumed has no time to live");
  }

  [Test]
  public async Task ATypeWithATimeToLive_BringsItAsync() {
    await Assert.That(ScheduledEventMode.Of(_of(_name<Presence>()), _resolver())).IsEqualTo((EventFlags.Ephemeral, (int?)30));
  }

  [Test]
  public async Task AnyOtherType_IsPermanentAsync() {
    await Assert.That(ScheduledEventMode.Of(_of(_name<Fact>()), _resolver())).IsEqualTo((EventFlags.None, (int?)null));
    await Assert.That(ScheduledEventMode.Of(_of(_name<Tick>()), resolver: null)).IsEqualTo((EventFlags.None, (int?)null))
      .Because("a host with no type catalog knows no ephemeral type");
    await Assert.That(ScheduledEventMode.Of(_of("Ns.Generic`1[[Ns.Item, Asm]], Asm"), _resolver())).IsEqualTo((EventFlags.None, (int?)null))
      .Because("the catalog does not name a generic type");
  }

  [Test]
  public async Task TheDefinition_MarksATypeWithNoModeOfItsOwnAsync() {
    await Assert.That(ScheduledEventMode.Of(_of(_name<Fact>()) with { Ephemeral = true }, _resolver())).IsEqualTo((EventFlags.Ephemeral, (int?)null));
    await Assert.That(ScheduledEventMode.Of(_of(_name<Presence>()) with { Ephemeral = true }, _resolver())).IsEqualTo((EventFlags.Ephemeral, (int?)30))
      .Because("a type's own time to live is kept");
  }

  [Test]
  public async Task ATypeAKeyedPerspectiveKeepsWhole_IsPermanentWhateverIsAskedAsync() {
    KeyedReachCatalog.Register("Tests.ScheduledKeptWhole", typeof(KeptWhole), KeyedReach.StreamWide);

    await Assert.That(ScheduledEventMode.Of(_of(_name<KeptWhole>()) with { Ephemeral = true }, _resolver())).IsEqualTo((EventFlags.None, (int?)null))
      .Because("the dispatcher keeps the type whole too: no reaper may delete it");
  }

  private static string _name<TEvent>() => TypeNameFormatter.FormatClrTypeName(typeof(TEvent));

  private static ScheduleDefinition _of(string eventType) => new() { EventType = eventType, AuthorityPrincipalId = Guid.NewGuid() };

  private static EphemeralModeResolver _resolver() => new(new Catalog());

  private sealed class Catalog : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => [
      new(typeof(Tick), _name<Tick>(), "event", null) { Ephemeral = new EphemeralInfo(Destruction.WhenConsumed, TransientStorage.PersistedRow) },
      new(typeof(Presence), _name<Presence>(), "event", null) {
        Ephemeral = new EphemeralInfo(Destruction.AfterTtl, TransientStorage.PersistedRow, TtlSeconds: 30),
      },
      new(typeof(KeptWhole), _name<KeptWhole>(), "event", null) { Ephemeral = new EphemeralInfo(Destruction.WhenConsumed, TransientStorage.PersistedRow) },
      new(typeof(Fact), _name<Fact>(), "event", null),
    ];
  }
}
