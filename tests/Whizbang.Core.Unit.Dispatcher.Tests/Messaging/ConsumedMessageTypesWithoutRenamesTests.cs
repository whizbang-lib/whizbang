// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// The consumed event types of a service where no message was renamed, none is represented and no name was learned: most
/// services. The other tests of <see cref="ConsumedMessageTypes"/> are in a project whose own messages are renamed and
/// represented, which is one process-wide table, so this case can only be reached from a project that has none. This one
/// has none, and the test says so first.
/// </summary>
/// <docs>extending/internals/receptor-registry-query#what-a-service-consumes</docs>
/// <code-under-test>src/Whizbang.Core/Messaging/ConsumedMessageTypes.cs</code-under-test>
public class ConsumedMessageTypesWithoutRenamesTests {
  [Test]
  public async Task EventTypeNames_WhenNoMessageHasAnotherName_AreTheRegistrysOwnAnswerAsync() {
    await Assert.That(RenamedTypeAssociations.From(catalog: null)).IsEmpty()
      .Because("this project declares no renamed or represented message and learns no name; move the test if that changes");
    string[] consumed = ["MyApp.Zeta, MyApp", "MyApp.Alpha, MyApp"];
    var services = new ServiceCollection();
    services.AddSingleton<IConsumerRegistry>(new FixedRegistry(consumed));
    await using var provider = services.BuildServiceProvider();

    var names = ConsumedMessageTypes.EventTypeNames(provider);

    await Assert.That(names).IsSameReferenceAs(consumed)
      .Because("with no other name to add, the registry's answer is given as it is: the order is the registry's to keep, and nothing is copied");
  }

  private sealed class FixedRegistry(IReadOnlyList<string> events) : IConsumerRegistry {
    public bool HasAnyConsumer(string messageType) => events.Contains(messageType);
    public IReadOnlyList<string> GetConsumedEventTypes() => events;
  }
}
