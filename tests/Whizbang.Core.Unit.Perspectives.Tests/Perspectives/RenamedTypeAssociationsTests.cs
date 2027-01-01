// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>The former names a start registers beside each renamed type's current one.</summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/RenamedTypeAssociations.cs</code-under-test>
public class RenamedTypeAssociationsTests {
  private sealed class First;
  private sealed class Second;

  private static readonly string _first = TypeNameFormatter.Format(typeof(First));
  private static readonly string _second = TypeNameFormatter.Format(typeof(Second));

  private static string _former(string name) => TypeNameFormatter.FormatFormerName(typeof(First), name);

  private static MessageTypeCatalogEntry _entry(Type type, string kind, params string[] formerNames) =>
    new(type, TypeNameFormatter.GetFullName(TypeNameFormatter.Format(type)), kind, null) { FormerNames = formerNames };

  private static string _json(params (string Message, string Kind, string Target)[] entries) =>
    "[" + string.Join(",", entries.Select(e =>
      $"{{\"MessageType\":\"{JsonEncodedText.Encode(e.Message)}\",\"AssociationType\":\"{e.Kind}\",\"TargetName\":\"{e.Target}\",\"ServiceName\":\"App\"}}")) + "]\n";

  private static List<(string, string, string)> _read(string json) {
    using var document = JsonDocument.Parse(json);
    return [.. document.RootElement.EnumerateArray().Select(e => (
      e.GetProperty("MessageType").GetString()!, e.GetProperty("AssociationType").GetString()!, e.GetProperty("TargetName").GetString()!))];
  }

  // With no representations, whatever other tests of this process registered.
  private static IReadOnlyList<RenamedMessageType> _from(IMessageTypeCatalog? catalog) => RenamedTypeAssociations.From(catalog, new MessageRepresentations());

  [Test]
  public async Task From_ListsEachRenamedMessage_WithItsFormerStoredNamesAsync() {
    var renamed = _from(new Catalog(
      _entry(typeof(First), "event", "Old.B", "Old.A", " ", "Old.A", "Old.C, Old.Assembly"),
      _entry(typeof(Second), "event")));

    await Assert.That(renamed.Count).IsEqualTo(1);
    await Assert.That(renamed[0].CurrentName).IsEqualTo(_first);
    await Assert.That(renamed[0].FormerNames).IsEquivalentTo([_former("Old.A"), _former("Old.B"), "Old.C, Old.Assembly"]);
  }

  [Test]
  public async Task From_LeavesOutAFormerNameThatIsALivingTypesNameAsync() {
    var renamed = _from(new Catalog(
      _entry(typeof(First), "event", _second), _entry(typeof(Second), "event", _first)));

    await Assert.That(renamed).IsEmpty()
      .Because("messages under a living type's name are that type's; two types that swapped names must not get each other's");
  }

  [Test]
  public async Task From_ListsAMessageALocalTypeRepresents_BesideTheTypesFormerNamesAsync() {
    var represented = _represented(("Sales.Cart, Sales", typeof(First)), ("Sales.Cart, Sales.Contracts", typeof(First)), ("Sales.Order, Sales", typeof(Second)));

    var others = RenamedTypeAssociations.From(new Catalog(_entry(typeof(First), "event", "Old.A")), represented);

    await Assert.That(others.Single(r => r.CurrentName == _first).FormerNames)
      .IsEquivalentTo([_former("Old.A"), "Sales.Cart, Sales", "Sales.Cart, Sales.Contracts"]);
    await Assert.That(others.Single(r => r.CurrentName == _second).FormerNames).IsEquivalentTo(["Sales.Order, Sales"]);
    await Assert.That(RenamedTypeAssociations.From(null, represented).Count).IsEqualTo(2).Because("what a type represents is not the catalog's to say");
  }

  [Test]
  public async Task From_LeavesOutARepresentedMessageThisServiceHasTheRealTypeOfAsync() {
    // The real type reads it, so delivering it to the stand-in's handlers would queue work nothing completes.
    await Assert.That(RenamedTypeAssociations.From(new Catalog(_entry(typeof(Second), "event")), _represented((_second, typeof(First))))).IsEmpty();
  }

  private sealed class Converter(Type[] sources, params Type[] targets) : IEventUpcaster {
    public IReadOnlyList<Type> SourceTypes => sources;
    public IReadOnlyList<Type> TargetTypes => targets;
    public bool CanUpcast(IEvent storedEvent) => false;
    public IEvent Upcast(IEvent storedEvent) => storedEvent;
  }

  /// <summary>
  /// #2837: unlike a former name, what a converter reads may well be a living type of this service. The events of that type
  /// are what the converter is there for, so its name is kept, and so is every name its own events are stored under.
  /// </summary>
  [Test]
  public async Task From_ListsWhatAConverterTurnsIntoAType_UnderEveryNameItIsStoredByAsync() {
    var catalog = new Catalog(_entry(typeof(First), "event", "Old.A"), _entry(typeof(Second), "event", "Old.Second"));
    var formerSecond = TypeNameFormatter.FormatFormerName(typeof(Second), "Old.Second");
    var represented = _represented(("Sales.Order, Sales", typeof(Second)));
    var upcasters = new MessageUpcasterPipeline([new Converter([typeof(Second)], typeof(First), typeof(string))]);

    var others = RenamedTypeAssociations.From(catalog, represented, upcasters);

    await Assert.That(others.Single(r => r.CurrentName == _first).FormerNames).IsEquivalentTo([_former("Old.A"), _second, formerSecond, "Sales.Order, Sales"]);
    await Assert.That(others.Single(r => r.CurrentName == _second).FormerNames).IsEquivalentTo([formerSecond, "Sales.Order, Sales"]);
    await Assert.That(others.Single(r => r.CurrentName == TypeNameFormatter.Format(typeof(string))).FormerNames).IsEquivalentTo([_second, formerSecond, "Sales.Order, Sales"]);
    await Assert.That(others.Select(r => r.CurrentName)).IsInOrder();
    await Assert.That(RenamedTypeAssociations.From(null, new MessageRepresentations(), upcasters).Count).IsEqualTo(2);
  }

  private static MessageRepresentations _represented(params (string Message, Type Type)[] claims) {
    var table = new MessageRepresentations();
    foreach (var (message, type) in claims) {
      table.Register(new(message, 0, type, [], []));
    }
    return table;
  }

  [Test]
  public async Task From_NoCatalog_AnUnavailableOne_OrOnlyARenamedPerspective_IsEmptyAsync() {
    await Assert.That(_from(null)).IsEmpty();
    await Assert.That(_from(new Catalog(_entry(typeof(First), "event", "Old.A")) { IsAvailable = false })).IsEmpty();
    await Assert.That(_from(new Catalog(_entry(typeof(First), "perspective", "Old.A")))).IsEmpty();
  }

  [Test]
  public async Task WithFormerNames_CopiesEveryEntryOfTheRenamedType_AndNoOtherAsync() {
    var json = _json((_first, "perspective", "P1"), (_first, "perspective", "P2"), (_second, "perspective", "P1"));

    var registered = _read(RenamedTypeAssociations.WithFormerNames(json, [new(_first, [_former("Old.A"), _former("Old.B")])]));

    await Assert.That(registered).IsEquivalentTo([
      (_first, "perspective", "P1"), (_first, "perspective", "P2"), (_second, "perspective", "P1"),
      (_former("Old.A"), "perspective", "P1"), (_former("Old.B"), "perspective", "P1"),
      (_former("Old.A"), "perspective", "P2"), (_former("Old.B"), "perspective", "P2"),
    ]);
  }

  [Test]
  public async Task WithFormerNames_AnEntryAlreadyPresent_IsNotRepeatedAsync() {
    var json = _json((_first, "perspective", "P1"), (_former("Old.A"), "perspective", "P1"));

    var registered = RenamedTypeAssociations.WithFormerNames(json, [new(_first, [_former("Old.A")])]);

    await Assert.That(registered).IsEqualTo(json)
      .Because("the registration's upsert refuses the same row twice in one call, which would fail the start");
  }

  [Test]
  public async Task WithFormerNames_NothingRenamed_IsTheSameTextAsync() {
    var json = _json((_second, "perspective", "P1"));

    await Assert.That(RenamedTypeAssociations.WithFormerNames(json, null)).IsEqualTo(json);
    await Assert.That(RenamedTypeAssociations.WithFormerNames(json, [])).IsEqualTo(json);
    await Assert.That(RenamedTypeAssociations.WithFormerNames(json, [new(_first, [_former("Old.A")])])).IsEqualTo(json);
    await Assert.That(RenamedTypeAssociations.WithFormerNames("[]", [new(_first, [_former("Old.A")])])).IsEqualTo("[]");
  }

  [Test]
  public async Task Hash_ChangesWhenAFormerNameIsRecorded_AndOnlyThenAsync() {
    IReadOnlyList<RenamedMessageType> one = [new(_first, [_former("Old.A")])];
    IReadOnlyList<RenamedMessageType> two = [new(_first, [_former("Old.A"), _former("Old.B")])];

    await Assert.That(RenamedTypeAssociations.HashWithFormerNames("abc", null)).IsEqualTo("abc")
      .Because("an application that renamed nothing must not register again on upgrade");
    await Assert.That(RenamedTypeAssociations.HashWithFormerNames("abc", [])).IsEqualTo("abc");
    await Assert.That(RenamedTypeAssociations.HashWithFormerNames("", one)).IsEqualTo("");
    var first = RenamedTypeAssociations.HashWithFormerNames("abc", one);
    await Assert.That(first).IsNotEqualTo("abc");
    await Assert.That(first.Length).IsEqualTo(64).Because("the migration ledger holds a 64 character hash");
    await Assert.That(RenamedTypeAssociations.HashWithFormerNames("abc", two)).IsNotEqualTo(first);
    await Assert.That(RenamedTypeAssociations.HashWithFormerNames("abc", [new(_first, [_former("Old.A")])])).IsEqualTo(first);
  }

  private sealed class Catalog(params MessageTypeCatalogEntry[] entries) : IMessageTypeCatalog {
    public bool IsAvailable { get; init; } = true;
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => entries;
  }
}
