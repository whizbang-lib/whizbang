// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>A message others send under names of their own.</summary>
public sealed record BusyParcelSent([property: StreamId] Guid Id) : IEvent;

/// <summary>Messages arrive on many threads, and each can teach a name while another lists them (#3375).</summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <code-under-test>src/Whizbang.Core/Messaging/LearnedMessageNames.cs</code-under-test>
public class LearnedMessageNamesConcurrencyTests {
  [Test]
  public async Task TheNamesCanBeListed_WhileOthersAreLearnedAsync() {
    var key = new MessageContractStamp { Key = TypeNameFormatter.GetFullName(TypeNameFormatter.Format(typeof(BusyParcelSent))), Version = 1 };
    var learned = new LearnedMessageNames();
    var learning = Task.Run(() => Parallel.For(0, LearnedMessageNames.LIMIT, i => learned.Learn($"Shop.Busy{i}, Shop", key)));
    var listed = 0;
    while (!learning.IsCompleted) {
      listed = Math.Max(listed, learned.GetAll().Count);
    }
    await learning;

    await Assert.That(listed).IsLessThanOrEqualTo(LearnedMessageNames.LIMIT);
    await Assert.That(learned.GetAll().Count).IsEqualTo(LearnedMessageNames.LIMIT);
  }
}
