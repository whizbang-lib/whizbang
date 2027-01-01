// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>#3373: which local types stand for a message, and two that claim the same one.</summary>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
/// <code-under-test>src/Whizbang.Core/Messaging/MessageRepresentations.cs</code-under-test>
public class MessageRepresentationsTests {
  private sealed class First;

  private sealed class Second;

  private sealed class Any;

  [Test]
  public async Task AMessagesTypes_AreFoundByItsStoredName_NewestFirst_AndAnyVersionLastAsync() {
    var table = _table(_of("Sales.Cart", 1, typeof(First)), _of("Sales.Cart", 0, typeof(Any)), _of("Sales.Cart", 2, typeof(Second)), _of("Sales.Order", 9, typeof(First)));

    foreach (var name in new[] { "Sales.Cart", "Sales.Cart, Sales.Contracts", "Sales.Cart, Sales.Contracts, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null" }) {
      await Assert.That(table.Of(name).Select(static r => r.Type).ToArray()).IsEquivalentTo([typeof(Second), typeof(First), typeof(Any)]).Because(name);
      await Assert.That(table.Of(name)[0].Version).IsEqualTo(2);
      await Assert.That(table.Of(name)[^1].Version).IsEqualTo(0);
    }
  }

  [Test]
  public async Task AMessageNothingRepresents_HasNoneAsync() {
    await Assert.That(new MessageRepresentations().IsEmpty).IsTrue();
    await Assert.That(new MessageRepresentations().Of("Sales.Cart").Count).IsEqualTo(0);
    var table = _table(_of("Sales.Cart", 1, typeof(First)));

    await Assert.That(table.IsEmpty).IsFalse();
    await Assert.That(table.Of("Sales.Order").Count).IsEqualTo(0);
    await Assert.That(table.Of("sales.cart").Count).IsEqualTo(0).Because("type names tell case apart");
    await Assert.That(table.Of("").Count).IsEqualTo(0);
  }

  [Test]
  public async Task TheSameRegistrationAgain_IsNoConflict_AndTwoTypesForOneVersionAreAsync() {
    var table = _table(_of("Sales.Cart", 1, typeof(First)), _of("Sales.Cart", 1, typeof(First)));
    await Assert.That(table.Of("Sales.Cart").Count).IsEqualTo(1);
    await Assert.That(table.FindConflicts().Count).IsEqualTo(0);

    table.Register(_of("Sales.Cart", 1, typeof(Second)));
    table.Register(_of("Sales.Cart", 0, typeof(First)));
    table.Register(_of("Sales.Cart", 0, typeof(Any)));

    await Assert.That(table.FindConflicts().Count).IsEqualTo(2);
    await Assert.That(table.FindConflicts()[0]).Contains("any version of message 'Sales.Cart'");
    await Assert.That(table.FindConflicts()[1]).Contains("version 1 of message 'Sales.Cart'").And.Contains(nameof(First)).And.Contains(nameof(Second));
  }

  [Test]
  public async Task AMessageSentFromTwoAssemblies_IsOneMessage_ReadOnceByEachTypeAsync() {
    var table = _table(_of("Sales.Cart, Sales", 1, typeof(First)), _of("Sales.Cart, Sales.Contracts", 1, typeof(First)));

    await Assert.That(table.FindConflicts().Count).IsEqualTo(0);
    await Assert.That(table.Of("Sales.Cart, Anywhere").Count).IsEqualTo(1).Because("a type that refused a message must not be asked, or named in the refusal, twice");
    await Assert.That(table.GetAll().Select(static r => r.Message).ToArray()).IsEquivalentTo(["Sales.Cart, Sales", "Sales.Cart, Sales.Contracts"])
      .Because("what delivers it has to know both");

    table.Register(_of("Sales.Cart, Sales.Later", 1, typeof(Second)));
    await Assert.That(table.FindConflicts().Single()).Contains("version 1 of message 'Sales.Cart'").And.Contains(nameof(First)).And.Contains(nameof(Second));
  }

  [Test]
  public async Task RegistrationsWhileReading_LoseNothingAsync() {
    var table = new MessageRepresentations();
    await Parallel.ForAsync(1, 200, async (version, _) => {
      table.Register(_of("Sales.Cart", version, typeof(First)));
      await Assert.That(table.Of("Sales.Cart").Any(r => r.Version == version)).IsTrue();
    });

    await Assert.That(table.Of("Sales.Cart").Count).IsEqualTo(199);
  }

  [Test]
  public async Task AHostWithAConflict_DoesNotStart_AndSaysWhichTypesAsync() {
    var table = _table(_of("Sales.Cart", 1, typeof(First)), _of("Sales.Cart", 1, typeof(Second)));

    var failed = new MessageRepresentationsValidator().Validate(null, new MessageRepresentationsOptions { Representations = table });
    await Assert.That(failed.Failed).IsTrue();
    await Assert.That(failed.FailureMessage).Contains("version 1 of message 'Sales.Cart'");
    await Assert.That(new MessageRepresentationsValidator().Validate(null, new MessageRepresentationsOptions { Representations = new() }).Succeeded).IsTrue();
  }

  [Test]
  public async Task EveryHost_RunsTheCheckWhenItStartsAsync() {
    var services = new ServiceCollection();
    services.AddWhizbang();

    await Assert.That(services.Count(static d => d.ServiceType == typeof(IValidateOptions<MessageRepresentationsOptions>)
      && d.ImplementationType == typeof(MessageRepresentationsValidator))).IsEqualTo(1);
  }

  private static MessageRepresentation _of(string message, int version, Type type) => new(message, version, type, [], []);

  private static MessageRepresentations _table(params MessageRepresentation[] representations) {
    var table = new MessageRepresentations();
    foreach (var representation in representations) {
      table.Register(representation);
    }
    return table;
  }
}
