// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Temporal;

namespace Whizbang.Core.Tests.Temporal;

/// <summary>
/// #3282: a schedule stores its event type's name, which a rename leaves behind, and its pinned id, which it does not. The
/// two are related through the message type catalog: its pinned ids, and the former names the pinned-type ledger records.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#an-event-type-that-is-renamed</docs>
/// <code-under-test>src/Whizbang.Core/Temporal/ScheduledTypeNames.cs</code-under-test>
[Category("Unit")]
public class ScheduledTypeNamesTests {
  private const string RENAMED_ID = "0b7f2f0e-5a0e-4a57-9a0c-3f2a4d1c8e11";
  private const string PLAIN_ID = "1C8D3A1F-6B1F-4B68-8B1D-4A3B5E2D9F22";

  private sealed record Renamed : IEvent;
  private sealed record Plain : IEvent;
  private sealed record Unpinned : IEvent;
  private sealed record BadPin : IEvent;

  [Test]
  public async Task AType_IsFoundByItsStoredName_AndByEachNameItHadAsync() {
    var names = new ScheduledTypeNames(new Catalog());

    await Assert.That(names.PinnedIdOf(TypeNameFormatter.Format(typeof(Renamed)))).IsEqualTo(Guid.Parse(RENAMED_ID));
    await Assert.That(names.PinnedIdOf("Old.Ns.Before, Whizbang.Core")).IsEqualTo(Guid.Parse(RENAMED_ID));
    await Assert.That(names.PinnedIdOf("Old.Ns.Moved, Old.Assembly")).IsEqualTo(Guid.Parse(RENAMED_ID))
      .Because("the ledger names the assembly of a type that moved");
    await Assert.That(names.PinnedIdOf(TypeNameFormatter.Format(typeof(Plain)))).IsEqualTo(Guid.Parse(PLAIN_ID));
  }

  [Test]
  public async Task AFormerNameThatALivingTypeNowHas_IsTheLivingTypesAsync() {
    await Assert.That(new ScheduledTypeNames(new Catalog()).PinnedIdOf(TypeNameFormatter.FormatClrTypeName(typeof(Plain))))
      .IsEqualTo(Guid.Parse(PLAIN_ID)).Because("the renamed type gave the name up and another type took it");
  }

  [Test]
  public async Task ATypeWithNoPinnedId_OrThatTheCatalogDoesNotName_HasNoneAsync() {
    var names = new ScheduledTypeNames(new Catalog());

    await Assert.That(names.PinnedIdOf(TypeNameFormatter.Format(typeof(Unpinned)))).IsNull();
    await Assert.That(names.PinnedIdOf(TypeNameFormatter.Format(typeof(BadPin)))).IsNull().Because("a pinned id is a GUID (WHIZ112)");
    await Assert.That(names.PinnedIdOf("Nobody.Knows, This")).IsNull();
    await Assert.That(names.PinnedIdOf("Ns.Generic`1[[Ns.Item, Asm]], Asm")).IsNull();
    await Assert.That(new ScheduledTypeNames(null).PinnedIdOf("Anything, At.All")).IsNull();
  }

  [Test]
  public async Task OnlyRenamedTypes_AreSentToTheClaim_ByTheirCurrentStoredNameAsync() {
    using var sent = JsonDocument.Parse(new ScheduledTypeNames(new Catalog()).CurrentNamesJson!);

    var property = sent.RootElement.EnumerateObject().Single();
    await Assert.That(property.Name).IsEqualTo(RENAMED_ID).Because("a uuid reads as lower-case text in the database");
    await Assert.That(property.Value.GetString()).IsEqualTo(TypeNameFormatter.Format(typeof(Renamed)));
  }

  [Test]
  public async Task WithNoRenamedType_NothingIsSentAsync() {
    await Assert.That(new ScheduledTypeNames(null).CurrentNamesJson).IsNull();
    await Assert.That(new ScheduledTypeNames(NullMessageTypeCatalog.Instance).CurrentNamesJson).IsNull();
  }

  private sealed class Catalog : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => [
      new(typeof(Renamed), TypeNameFormatter.FormatClrTypeName(typeof(Renamed)), "event", RENAMED_ID) {
        FormerNames = ["Old.Ns.Before", "Old.Ns.Moved, Old.Assembly", TypeNameFormatter.FormatClrTypeName(typeof(Plain))],
      },
      new(typeof(Plain), TypeNameFormatter.FormatClrTypeName(typeof(Plain)), "event", PLAIN_ID),
      new(typeof(Unpinned), TypeNameFormatter.FormatClrTypeName(typeof(Unpinned)), "event", null) { FormerNames = ["Old.Ns.Unpinned"] },
      new(typeof(BadPin), TypeNameFormatter.FormatClrTypeName(typeof(BadPin)), "event", "not-a-guid"),
    ];
  }
}
