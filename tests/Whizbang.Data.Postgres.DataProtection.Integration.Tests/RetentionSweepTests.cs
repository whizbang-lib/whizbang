// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Locks;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>
/// Retention sweeps over PostgreSQL (#3009): a policy erases the keys of its class and purpose that are older than its
/// period, in bounded batches, each an ordinary erasure recorded as retention's and cascaded like any other; a dry run
/// reports exactly what the sweep then erases; and one instance of a service sweeps at a time, through the named locks in
/// the service's database. A key's age is measured on the test's clock.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectRetentionSweeper.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PostgresSubjectKeyStore.cs</code-under-test>
/// <docs>fundamentals/security/subject-data-protection#retention</docs>
[Category("Integration")]
[Category("Postgres")]
public class RetentionSweepTests {
  private static readonly DateTimeOffset _start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
  private static readonly SubjectRetentionPolicy _personalThirtyDays = new(DataClass.PersonalData, null, TimeSpan.FromDays(30));
  private const string IBAN = "XX00RETENTION00000001";

  private static MemberRegistered _registration(Guid member, string email) => new() {
    MemberId = member,
    Email = email,
    Interests = "retained-interests",
    Iban = IBAN,
    Phone = "+1-555-0101",
    Region = "EU",
  };

  [Test]
  [Timeout(300_000)]
  public async Task ADryRun_EqualsTheSweep_WhichErasesOnlyKeysOlderThanThePeriod_InBatches_RecordedAsRetentionAsync(CancellationToken cancellationToken) {
    var clock = new ErasureClock(_start);
    await using var databases = await ProtectedDrainDatabases.CreateAsync();
    await using var service = await ErasureService.StartAsync(
      databases, cancellationToken, withWorkers: true, configure: s => clock.Register(s, _personalThirtyDays));
    var sweeper = service.Services.GetRequiredService<ISubjectRetentionSweeper>();
    var oldOne = (Guid)TrackedGuid.New();
    var oldTwo = (Guid)TrackedGuid.New();
    var young = (Guid)TrackedGuid.New();
    await service.CommitAndDrainAsync(oldOne, _registration(oldOne, "old-one@example.com"), cancellationToken);
    await service.CommitAndDrainAsync(oldTwo, _registration(oldTwo, "old-two@example.com"), cancellationToken);
    clock.Advance(TimeSpan.FromDays(31));
    await service.CommitAndDrainAsync(young, _registration(young, "young@example.com"), cancellationToken);

    var preview = await sweeper.SweepAsync(dryRun: true, cancellationToken);
    var feedAfterPreview = await service.Services.GetRequiredService<ISubjectKeyStore>().GetErasureSequenceAsync(cancellationToken);
    var effect = await sweeper.SweepAsync(cancellationToken: cancellationToken);
    var again = await sweeper.SweepAsync(cancellationToken: cancellationToken);
    await service.Follower.PollAsync(cancellationToken);

    SubjectKeyRef[] expected = [new(oldOne, DataClass.PersonalData), new(oldTwo, DataClass.PersonalData)];
    await Assert.That(preview.AllKeys()).IsEquivalentTo(expected);
    await Assert.That(feedAfterPreview).IsEqualTo(0L).Because("a dry run erases nothing");
    await Assert.That(effect.AllKeys()).IsEquivalentTo(preview.AllKeys()).Because("the dry run equals the effect");
    await Assert.That(effect.Policies.Single().Erasures).IsEqualTo(2).Because("one key per bulk erasure, as configured");
    await Assert.That(again.AllKeys()).IsEmpty();
    var feed = await service.Services.GetRequiredService<ISubjectKeyStore>().ReadErasuresAsync(0, 10, cancellationToken);
    await Assert.That(feed.Count).IsEqualTo(2);
    foreach (var erasure in feed) {
      await Assert.That(erasure.Selector.Origin).IsEqualTo(SubjectErasureOrigin.Retention);
      await Assert.That(erasure.Selector.Classes).IsEquivalentTo([DataClass.PersonalData]);
      await Assert.That(erasure.Selector.Purposes).IsEquivalentTo(new string?[] { null });
      await Assert.That(erasure.Selector.Subjects!.Count).IsEqualTo(1);
      await Assert.That(erasure.Selector.CreatedBefore).IsEqualTo(clock.GetUtcNow() - TimeSpan.FromDays(30));
    }
    await Assert.That((await service.TombstonesAsync(cancellationToken)).Split(" | ").All(t => t.StartsWith("retention:", StringComparison.Ordinal))).IsTrue();
    var cards = await service.TextOfAsync<ContactCardModel>(cancellationToken);
    await Assert.That(cards).DoesNotContain("old-one@example.com").And.DoesNotContain("old-two@example.com")
      .And.Contains("young@example.com").Because("only keys older than the period are erased");
    await Assert.That(cards).Contains(IBAN).And.Contains("retained-interests")
      .Because("a policy erases its own class and purpose: financial data and the marketing purpose have no policy here");
    await Assert.That(service.Meter(SubjectDataProtectionMetrics.ERASURE_REQUESTS, ("level", "selector"), ("origin", "retention"))).IsEqualTo(2);
    await Assert.That(service.Meter(SubjectDataProtectionMetrics.KEYS_DESTROYED, ("origin", "retention"))).IsEqualTo(2);
    await Assert.That(service.Meter(SubjectDataProtectionMetrics.STREAMS_REBUILT)).IsEqualTo(2);
  }

  [Test]
  [Timeout(300_000)]
  public async Task WhileOneInstanceHoldsTheSweepLock_AnotherInstancesSweepErasesNothing_ThenSweepsOnceItIsFreeAsync(CancellationToken cancellationToken) {
    var clock = new ErasureClock(_start);
    await using var databases = await ProtectedDrainDatabases.CreateAsync();
    await using var one = await ErasureService.StartAsync(databases, cancellationToken, configure: s => clock.Register(s, _personalThirtyDays));
    await using var other = await ErasureService.StartAsync(databases, cancellationToken, configure: s => clock.Register(s, _personalThirtyDays));
    // A session holding is the holding of a live instance: one that is not registered is void, and taken over.
    await using (var connection = new Npgsql.NpgsqlConnection(databases.ConnectionString)) {
      await connection.OpenAsync(cancellationToken);
      await ProtectedDrainDatabases.RegisterAsync(connection, ProtectedDrainWorkers.Instance, cancellationToken);
    }
    SubjectKeyRef key = new((Guid)TrackedGuid.New(), DataClass.PersonalData);
    await one.Services.GetRequiredService<ISubjectKeyStore>().GetOrCreateManyAsync([key], cancellationToken);
    clock.Advance(TimeSpan.FromDays(31));

    SubjectRetentionSweepResult refused;
    await using (await other.Services.GetRequiredService<ILocks>()
        .AcquireSessionAsync<SubjectRetentionSweepLock>(SubjectRetentionSweepLock.KEY, cancellationToken: cancellationToken)) {
      refused = await one.Services.GetRequiredService<ISubjectRetentionSweeper>().SweepAsync(cancellationToken: cancellationToken);
    }
    var swept = await one.Services.GetRequiredService<ISubjectRetentionSweeper>().SweepAsync(cancellationToken: cancellationToken);

    await Assert.That(refused.HeldElsewhere).IsTrue().Because("the lock is in the service's database, so it holds across instances");
    await Assert.That(refused.AllKeys()).IsEmpty();
    await Assert.That(swept.HeldElsewhere).IsFalse();
    await Assert.That(swept.AllKeys()).IsEquivalentTo([key]);
  }
}
