// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// The memory of which attempt of an occurrence failed its delivery (#3364): the same attempt seen again is held, a
/// later attempt is the retry and is let through, and the memory is bounded.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/FailedDeliveryMemo.cs</code-under-test>
[Category("Workers")]
public class FailedDeliveryMemoTests {
  [Test]
  public async Task AnOccurrenceNeverRemembered_IsNotTheAttemptThatFailedAsync() {
    var memo = new FailedDeliveryMemo();

    await Assert.That(memo.IsTheAttemptThatFailed((Guid)TrackedGuid.New(), attempt: 1)).IsFalse();
  }

  [Test]
  public async Task TheAttemptThatFailed_SeenAgain_IsRecognized_EveryTimeAsync() {
    var memo = new FailedDeliveryMemo();
    var id = (Guid)TrackedGuid.New();
    memo.Remember(id, attempt: 1);

    await Assert.That(memo.IsTheAttemptThatFailed(id, attempt: 1)).IsTrue();
    await Assert.That(memo.IsTheAttemptThatFailed(id, attempt: 1)).IsTrue()
      .Because("the row can be fetched any number of times before its failure lands");
    await Assert.That(memo.Count).IsEqualTo(1);
  }

  [Test]
  public async Task ALaterAttempt_IsTheRetry_AndTheEntryIsDroppedAsync() {
    var memo = new FailedDeliveryMemo();
    var id = (Guid)TrackedGuid.New();
    memo.Remember(id, attempt: 1);

    await Assert.That(memo.IsTheAttemptThatFailed(id, attempt: 2)).IsFalse();
    await Assert.That(memo.Count).IsEqualTo(0);
  }

  [Test]
  public async Task ARetryThatFailsToo_IsRememberedOnItsOwnAttemptAsync() {
    var memo = new FailedDeliveryMemo();
    var id = (Guid)TrackedGuid.New();
    memo.Remember(id, attempt: 1);
    // The retry was never asked about (another path remembered it first): the newer attempt replaces the older.
    memo.Remember(id, attempt: 2);

    await Assert.That(memo.IsTheAttemptThatFailed(id, attempt: 2)).IsTrue();
    await Assert.That(memo.Count).IsEqualTo(1);
  }

  [Test]
  [Arguments(2)]
  [Arguments(0)]
  public async Task AtCapacity_TheOldestEntryIsEvictedAsync(int capacity) {
    // A capacity that is not positive is the default, so nothing is evicted here.
    var memo = new FailedDeliveryMemo(capacity);
    var first = (Guid)TrackedGuid.New();
    var second = (Guid)TrackedGuid.New();
    var third = (Guid)TrackedGuid.New();
    memo.Remember(first, attempt: 1);
    memo.Remember(second, attempt: 1);
    memo.Remember(third, attempt: 1);

    await Assert.That(memo.IsTheAttemptThatFailed(first, attempt: 1)).IsEqualTo(capacity == 0);
    await Assert.That(memo.IsTheAttemptThatFailed(second, attempt: 1)).IsTrue();
    await Assert.That(memo.IsTheAttemptThatFailed(third, attempt: 1)).IsTrue();
    await Assert.That(memo.Count).IsEqualTo(capacity == 0 ? 3 : 2);
  }
}
