// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// The bounded wait a synchronous document reader falls back to when a key is not cached (#2918): it is counted, it waits
/// for the key store on the calling thread while the store answers from another, and it fails once
/// <c>KeyFetchTimeout</c> passes. Component: the wait is a real block on one thread released from a second, and the
/// timeout is the runtime's own (moved from Whizbang.Core.Tests by the test-purity guard, #1264).
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedPayloadLeases.cs</code-under-test>
public class ProtectedKeyWaitTests {
  [Test]
  public async Task ASynchronousRead_OfAKeyNotCached_IsCounted_AndWaitsForTheStoreAsync() {
    var pending = new PendingStore();
    var leases = new ProtectedPayloadLeases(
      new SubjectKeyCache(pending, Microsoft.Extensions.Options.Options.Create(new SubjectKeyCacheOptions()), new FakeTimeProvider()),
      new AesGcmFieldCipher());
    // The store answers only once the reader is counted as waiting: no clock decides the order.
    var answer = Task.Run(() => {
      SpinWait.SpinUntil(() => leases.BlockingFetches > 0);
      pending.Answer();
    });

    var key = leases.KeyForRead(new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Health));
    await answer;

    await Assert.That(key).IsNull().Because("the store holds no such key");
    await Assert.That(leases.BlockingFetches).IsEqualTo(1);
  }

  [Test]
  public async Task ASynchronousRead_TheStoreNeverAnswers_FailsOnceTheTimeoutPassesAsync() {
    var leases = new ProtectedPayloadLeases(
      new SubjectKeyCache(new PendingStore(), Microsoft.Extensions.Options.Options.Create(new SubjectKeyCacheOptions()), new FakeTimeProvider()),
      new AesGcmFieldCipher()) { KeyFetchTimeout = TimeSpan.FromMilliseconds(1) };

    await Assert.That(() => leases.KeyForRead(new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Health)))
      .Throws<ProtectedDataException>().WithMessageContaining("did not answer");
  }

  /// <summary>A key store whose reads answer only when told to.</summary>
  private sealed class PendingStore : ISubjectKeyStore {
    private readonly TaskCompletionSource<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> _answer =
      new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Answer() => _answer.SetResult(new Dictionary<SubjectKeyRef, SubjectKey>());

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
      new(_answer.Task);

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetOrCreateManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
      new(_answer.Task);

    public ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public ValueTask<long> GetErasureSequenceAsync(CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public ValueTask<IReadOnlyList<SubjectErasure>> ReadErasuresAsync(long afterSequence, int max, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
  }
}
