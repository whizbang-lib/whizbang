// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// Whether a received order-critical event waits for its predecessor, and for how long (#1627): it waits only when the
/// producer named a predecessor and this service consumes the predecessor's type, at most the event type's own gap wait
/// (<c>[SequenceIntegrity(GapWaitMilliseconds = ...)]</c>) or else the configured <see cref="WhizbangCoreOptions.SequenceGapWait"/>.
/// A predecessor of a type it does not consume never arrives here, so the event does not wait for it.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/SequenceGapWaitPolicy.cs</code-under-test>
[Category("Unit")]
public class SequenceGapWaitPolicyTests {
  private sealed class LedgerEvent;
  private sealed class PatientLedgerEvent;

  private const string CONSUMED = "Orders.OrderCreated, Orders";
  private const string NOT_CONSUMED = "Billing.InvoiceDrafted, Billing";
  private static readonly string _ledger = TypeNameFormatter.Format(typeof(LedgerEvent));
  private static readonly string _patient = TypeNameFormatter.Format(typeof(PatientLedgerEvent));

  private sealed class Catalog : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => [
      new(typeof(LedgerEvent), TypeNameFormatter.FormatClrTypeName(typeof(LedgerEvent)), "event", null) {
        SequenceIntegrity = SequenceIntegrity.UntilStamped
      },
      new(typeof(PatientLedgerEvent), TypeNameFormatter.FormatClrTypeName(typeof(PatientLedgerEvent)), "event", null) {
        SequenceIntegrity = SequenceIntegrity.UntilStamped, SequenceGapWaitMilliseconds = 4000
      },
    ];
  }

  private sealed class Consumers(params string[] consumed) : IConsumerRegistry {
    public bool HasAnyConsumer(string messageType) => consumed.Contains(messageType, StringComparer.Ordinal);
  }

  private static SequenceGapWaitPolicy _policy(WhizbangCoreOptions? options = null, IConsumerRegistry? consumers = null) =>
    new(options ?? new WhizbangCoreOptions(), new Catalog(), consumers ?? new Consumers(CONSUMED));

  [Test]
  public async Task OutOfTheBox_AnEventWaitsThirtySecondsForAConsumedPredecessorAsync() {
    var options = new WhizbangCoreOptions();

    await Assert.That(options.SequenceGapWait).IsEqualTo(TimeSpan.FromSeconds(30));
    await Assert.That(_policy(options).WaitMilliseconds(_ledger, 41, CONSUMED)).IsEqualTo(30_000);
  }

  [Test]
  public async Task TheEventTypesOwnGapWait_WinsOverTheConfiguredOneAsync() {
    await Assert.That(_policy().WaitMilliseconds(_patient, 41, CONSUMED)).IsEqualTo(4000);
    await Assert.That(_policy(new WhizbangCoreOptions { SequenceGapWait = TimeSpan.FromMilliseconds(1500.2) })
      .WaitMilliseconds(_ledger, 41, CONSUMED)).IsEqualTo(1501).Because("a fraction of a millisecond rounds up");
    await Assert.That(_policy().WaitMilliseconds("Generic`1[[X, Y]], Z", 41, CONSUMED)).IsEqualTo(30_000)
      .Because("a name the catalog cannot address takes the configured gap wait");
  }

  [Test]
  public async Task APredecessorOfATypeThisServiceDoesNotConsume_IsNotWaitedForAsync() {
    await Assert.That(_policy().WaitMilliseconds(_ledger, 41, NOT_CONSUMED)).IsNull()
      .Because("it never arrives here, so waiting for it would only delay the stream");
  }

  [Test]
  public async Task NoPredecessor_IsTheNormalFlowAsync() {
    var policy = _policy();

    await Assert.That(policy.WaitMilliseconds(_ledger, null, CONSUMED)).IsNull()
      .Because("an older producer, and every event of the normal flow, send none");
    await Assert.That(policy.WaitMilliseconds(_ledger, 0, CONSUMED)).IsNull();
    await Assert.That(policy.WaitMilliseconds(_ledger, 41, null)).IsNull();
    await Assert.That(policy.WaitMilliseconds(_ledger, 41, " ")).IsNull();
  }

  [Test]
  public async Task AGapWaitOfZero_TurnsTheWaitOff_AndAHugeOneIsCappedAsync() {
    await Assert.That(_policy(new WhizbangCoreOptions { SequenceGapWait = TimeSpan.Zero }).WaitMilliseconds(_ledger, 41, CONSUMED)).IsNull();
    await Assert.That(_policy(new WhizbangCoreOptions { SequenceGapWait = TimeSpan.FromDays(100) }).WaitMilliseconds(_ledger, 41, CONSUMED))
      .IsEqualTo(int.MaxValue);
  }

  [Test]
  public async Task Create_ReadsTheHostsServices_AndFallsBackToTheDefaultsAsync() {
    await using var empty = new ServiceCollection().BuildServiceProvider();
    var fallback = SequenceGapWaitPolicy.Create(empty);
    await Assert.That(fallback.WaitMilliseconds(_ledger, 41, CONSUMED)).IsNull()
      .Because("without a consumer registry nothing says the predecessor will arrive here");

    await using var host = new ServiceCollection()
      .AddSingleton(new WhizbangCoreOptions { SequenceGapWait = TimeSpan.FromSeconds(2) })
      .AddSingleton<IMessageTypeCatalog>(new Catalog())
      .AddSingleton<IConsumerRegistry>(new Consumers(CONSUMED))
      .BuildServiceProvider();
    await Assert.That(SequenceGapWaitPolicy.Create(host).WaitMilliseconds(_ledger, 41, CONSUMED)).IsEqualTo(2000);
    await Assert.That(SequenceGapWaitPolicy.Create(host).WaitMilliseconds(_patient, 41, CONSUMED)).IsEqualTo(4000);
  }

  [Test]
  public async Task TheArguments_AreCheckedAsync() {
    await Assert.That(() => new SequenceGapWaitPolicy(null!, new Catalog(), null)).Throws<ArgumentNullException>();
    await Assert.That(() => new SequenceGapWaitPolicy(new WhizbangCoreOptions(), null!, null)).Throws<ArgumentNullException>();
    await Assert.That(() => SequenceGapWaitPolicy.Create(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => _policy().WaitMilliseconds(null!, 41, CONSUMED)).Throws<ArgumentNullException>();
  }
}
