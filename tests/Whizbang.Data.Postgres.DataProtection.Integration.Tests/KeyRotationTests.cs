// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>
/// #3089: data-key rotation in a service with real event, read model and snapshot tables. A lazy rotation seals new events
/// under the new version while everything written before still reads and replays. An eager re-encryption, after a
/// suspected compromise, finds every event, row and snapshot under the earlier version through the erasure locator,
/// re-seals each in place (an event keeps its id, version and position: only its sealed values' bytes change), retires the
/// earlier version, and leaves an audit record with no personal data; its dry run is exactly its effect. An interrupted run
/// resumes with what is left, a concurrent write is re-encrypted by the next pass, and an erasure mid-run wins.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectKeyRotator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PostgresSubjectErasureStore.cs</code-under-test>
/// <docs>fundamentals/security/subject-data-protection#eager-re-encryption</docs>
[Category("Integration")]
[Category("Postgres")]
public class KeyRotationTests {
  private const string PHONE = "+1-555-0100-rotate";
  private const string LATER_PHONE = "+1-555-0199-rotate";

  private static MemberRegistered _registration(Guid member, string phone = PHONE) => new() {
    MemberId = member,
    Email = "rotate-me@example.com",
    Interests = "rowing",
    Iban = "XX00ROTATE0000000001",
    Phone = phone,
    Region = "EU",
  };

  // A service whose key cache lets a version go at once, so retirement needs no wait; and a wrapper around its documents.
  private static Task<ErasureService> _serviceAsync(ProtectedDrainDatabases databases, CancellationToken ct,
      Func<ISubjectKeyReencryptionStore, ISubjectKeyReencryptionStore>? wrap = null) =>
    ErasureService.StartAsync(databases, ct, withWorkers: true, ownsDatabases: true, configure: services => {
      services.AddSingleton(Options.Create(new SubjectKeyCacheOptions { MaxAge = TimeSpan.Zero }));
      if (wrap is not null) {
        services.AddSingleton(wrap);
      }
    });

  private static string _directoryName => Whizbang.Core.TypeNameFormatter.GetPerspectiveName(typeof(DirectoryEntryPerspective));

  // How many sealed values of the service's events, rows and snapshots are under each version.
  private static async Task<(long Version1, long Version2)> _versionsAsync(ErasureService service, CancellationToken ct) {
    var table = await service.Databases.TableAsync<DirectoryEntryModel>();
    async Task<long> countAsync(int version) => await service.ScalarAsync<long>(
      $"SELECT (SELECT count(*) FROM wh_event_body, jsonb_path_query(event_data, '$.**.ver') v WHERE v = '{version}') "
      + $"+ (SELECT count(*) FROM \"{table}\", jsonb_path_query(data, '$.**.ver') v WHERE v = '{version}') "
      + $"+ (SELECT count(*) FROM wh_perspective_snapshots, jsonb_path_query(snapshot_data, '$.**.ver') v WHERE v = '{version}')", ct);
    return (await countAsync(1), await countAsync(2));
  }

  [Test]
  [Timeout(300_000)]
  public async Task ALazyRotation_SealsNewEventsUnderTheNewVersion_AndEverythingWrittenBeforeStillReadsAndReplaysAsync(CancellationToken cancellationToken) {
    await using var service = await _serviceAsync(await ProtectedDrainDatabases.CreateAsync(), cancellationToken);
    var member = (Guid)TrackedGuid.New();
    await service.CommitAndDrainAsync(member, _registration(member), cancellationToken);
    var rotator = service.Services.GetRequiredService<ISubjectKeyRotator>();

    var held = await service.Services.GetRequiredService<ISubjectKeyStore>().DescribeAsync(SubjectKeySelector.ForSubject(member), cancellationToken);
    var rotated = await rotator.RotateAsync(SubjectKeySelector.ForSubject(member), cancellationToken: cancellationToken);
    await service.CommitAndDrainAsync(member, _registration(member, LATER_PHONE), cancellationToken);
    var versions = await _versionsAsync(service, cancellationToken);
    var replay = await service.Services.GetRequiredService<IPerspectiveRebuilder>()
      .RebuildStreamsAsync(_directoryName, [member], cancellationToken);

    await Assert.That(rotated.Rotated.Count).IsEqualTo(held.Count).Because("every key the member holds");
    await Assert.That(held.Count).IsGreaterThanOrEqualTo(3).Because("at least the personal, marketing and financial keys");
    await Assert.That(rotated.Rotated.All(static v => v.Version == 2)).IsTrue();
    await Assert.That(versions.Version1).IsGreaterThan(0L).Because("what was written before keeps the version it pins");
    await Assert.That(versions.Version2).IsGreaterThan(0L).Because("the second event is sealed under the new version");
    await Assert.That(replay.Success).IsTrue().Because("events under both versions replay");
    await Assert.That(await service.ReadPhoneAsync(member, cancellationToken)).IsEqualTo(LATER_PHONE);
  }

  [Test]
  [Timeout(300_000)]
  public async Task AnEagerReencryption_ReSealsEveryEventRowAndSnapshot_RetiresTheOldVersion_AndItsDryRunIsItsEffectAsync(CancellationToken cancellationToken) {
    await using var service = await _serviceAsync(await ProtectedDrainDatabases.CreateAsync(), cancellationToken);
    var member = (Guid)TrackedGuid.New();
    var other = (Guid)TrackedGuid.New();
    await service.CommitAndDrainAsync(member, _registration(member), cancellationToken);
    await service.CommitAndDrainAsync(other, _registration(other), cancellationToken);
    var eventsBefore = await service.Databases.TextOfAsync("wh_event_store", cancellationToken);
    var rotator = service.Services.GetRequiredService<ISubjectKeyRotator>();
    var selector = SubjectKeySelector.ForSubject(member);
    var rotatedKeys = (await rotator.RotateAsync(selector, cancellationToken: cancellationToken)).Rotated.Count;

    var preview = await rotator.ReencryptAsync(selector, new SubjectKeyReencryptionOptions { DryRun = true, Retire = true }, cancellationToken);
    var afterPreview = await _versionsAsync(service, cancellationToken);
    var run = await rotator.ReencryptAsync(selector, new SubjectKeyReencryptionOptions { Retire = true }, cancellationToken);
    var afterRun = await _versionsAsync(service, cancellationToken);
    var keys = service.Services.GetRequiredService<ISubjectKeyStore>();
    var held = await keys.GetKeyVersionsAsync(await keys.DescribeAsync(selector, cancellationToken), cancellationToken);
    var replay = await service.Services.GetRequiredService<IPerspectiveRebuilder>()
      .RebuildStreamsAsync(_directoryName, [member], cancellationToken);
    var audit = await service.Databases.TextOfAsync("wh_subject_key_reencryptions", cancellationToken);

    await Assert.That(preview.Documents.Select(static d => d.Kind)).IsEquivalentTo(
      [SealedDocumentKind.Event, SealedDocumentKind.Row, SealedDocumentKind.Snapshot])
      .Because("the member's event, its sealed directory entry and that entry's snapshot; the contact card is plaintext");
    await Assert.That(afterPreview.Version2).IsEqualTo(0L).Because("a dry run changes nothing");
    await Assert.That(afterRun.Version2).IsGreaterThan(0L);
    await Assert.That(afterRun.Version2).IsEqualTo(afterPreview.Version1 - afterRun.Version1)
      .Because("every value moved from version 1 to version 2, and none was lost");
    await Assert.That(run.Documents).IsEquivalentTo(preview.Documents).Because("the dry run is exactly the effect");
    await Assert.That(run.Remaining).IsEqualTo(0);
    await Assert.That(run.Retired.Count).IsEqualTo(rotatedKeys).Because("version 1 of each of the member's keys");
    await Assert.That(held.Values.All(static v => v.Count == 1 && v[0].Version == 2)).IsTrue();
    await Assert.That(afterRun.Version1).IsGreaterThan(0L).Because("the other member's values were not rotated");
    await Assert.That(await service.Databases.TextOfAsync("wh_event_store", cancellationToken)).IsEqualTo(eventsBefore)
      .Because("an event keeps its id, stream, version, position and subjects: only its body's sealed bytes change");
    await Assert.That(replay.Success).IsTrue();
    await Assert.That(await service.ReadPhoneAsync(member, cancellationToken)).IsEqualTo(PHONE);
    await Assert.That(audit).DoesNotContain(member.ToString()).And.DoesNotContain(PHONE).And.Contains("\"selector_subject_count\":1")
      .Because("the audit records how many subjects, never which");
  }

  [Test]
  [Timeout(300_000)]
  public async Task AnInterruptedRun_ResumesWithWhatIsLeft_AndNothingIsReencryptedTwiceAsync(CancellationToken cancellationToken) {
    var failing = new FailingDocuments(failAfter: 1);
    await using var service = await _serviceAsync(await ProtectedDrainDatabases.CreateAsync(), cancellationToken, failing.Wrap);
    var member = (Guid)TrackedGuid.New();
    await service.CommitAndDrainAsync(member, _registration(member), cancellationToken);
    var rotator = service.Services.GetRequiredService<ISubjectKeyRotator>();
    var selector = SubjectKeySelector.ForSubject(member);
    await rotator.RotateAsync(selector, cancellationToken: cancellationToken);
    var preview = await rotator.ReencryptAsync(selector, new SubjectKeyReencryptionOptions { DryRun = true }, cancellationToken);

    await Assert.That(async () => await rotator.ReencryptAsync(selector, cancellationToken: cancellationToken)).Throws<InvalidOperationException>();
    failing.FailAfter = int.MaxValue;
    var resumed = await rotator.ReencryptAsync(selector, new SubjectKeyReencryptionOptions { Retire = true }, cancellationToken);

    await Assert.That(failing.Replaced.Count).IsEqualTo(preview.Documents.Count).Because("each document is replaced once, across both runs");
    await Assert.That(failing.Replaced).IsEquivalentTo(preview.Documents);
    await Assert.That(resumed.Documents.Count).IsEqualTo(preview.Documents.Count - 1);
    await Assert.That(resumed.Retired.Count).IsGreaterThanOrEqualTo(3);
    await Assert.That(await service.ReadPhoneAsync(member, cancellationToken)).IsEqualTo(PHONE);
  }

  [Test]
  [Timeout(300_000)]
  public async Task AConcurrentWrite_IsLeftByThePass_AndReencryptedByTheNextAsync(CancellationToken cancellationToken) {
    var concurrent = new FailingDocuments(failAfter: int.MaxValue);
    await using var service = await _serviceAsync(await ProtectedDrainDatabases.CreateAsync(), cancellationToken, concurrent.Wrap);
    var member = (Guid)TrackedGuid.New();
    await service.CommitAndDrainAsync(member, _registration(member), cancellationToken);
    var table = await service.Databases.TableAsync<DirectoryEntryModel>();
    var rotator = service.Services.GetRequiredService<ISubjectKeyRotator>();
    var selector = SubjectKeySelector.ForSubject(member);
    await rotator.RotateAsync(selector, cancellationToken: cancellationToken);
    // A write that lands between the run's read of the row and its replace, as a perspective's save would.
    concurrent.BeforeFirstRow = () => service.ExecuteAsync(
      $"UPDATE \"{table}\" SET data = jsonb_set(data, '{{Region}}', '\"US\"') WHERE id = '{member}'", cancellationToken);

    var run = await rotator.ReencryptAsync(selector, new SubjectKeyReencryptionOptions { Retire = true }, cancellationToken);
    var row = await service.Databases.TextOfAsync(table, cancellationToken);

    await Assert.That(run.ChangedConcurrently).IsEqualTo(1);
    await Assert.That(run.Remaining).IsEqualTo(0).Because("the next pass read the row again and re-encrypted it");
    await Assert.That(run.Retired.Count).IsGreaterThanOrEqualTo(3);
    await Assert.That(row).Contains("\"US\"").Because("the concurrent write is kept");
    await Assert.That(await service.ReadPhoneAsync(member, cancellationToken)).IsEqualTo(PHONE);
  }

  [Test]
  [Timeout(300_000)]
  public async Task AnErasureMidRun_Wins_TheRunStopsForTheSubject_AndTheCascadeStillClearsItAsync(CancellationToken cancellationToken) {
    var erasing = new FailingDocuments(failAfter: int.MaxValue);
    await using var service = await _serviceAsync(await ProtectedDrainDatabases.CreateAsync(), cancellationToken, erasing.Wrap);
    var member = (Guid)TrackedGuid.New();
    await service.CommitAndDrainAsync(member, _registration(member), cancellationToken);
    var rotator = service.Services.GetRequiredService<ISubjectKeyRotator>();
    var selector = SubjectKeySelector.ForSubject(member);
    await rotator.RotateAsync(selector, cancellationToken: cancellationToken);
    erasing.BeforeFirstReplace = async () => await service.Eraser.EraseSubjectAsync(member, cancellationToken: cancellationToken);

    var run = await rotator.ReencryptAsync(selector, new SubjectKeyReencryptionOptions { BatchSize = 1, Retire = true }, cancellationToken);
    await service.Follower.PollAsync(cancellationToken);

    await Assert.That(run.Erased.Count).IsGreaterThanOrEqualTo(3).Because("every key of the member was destroyed during the run");
    await Assert.That(run.Erased.All(k => k.Subject == member)).IsTrue();
    await Assert.That(run.Documents.Count).IsLessThanOrEqualTo(1).Because("only the document already in hand is rewritten");
    await Assert.That(run.Retired).IsEmpty();
    await Assert.That((await service.Services.GetRequiredService<ISubjectKeyStore>().DescribeAsync(selector, cancellationToken)).Count)
      .IsEqualTo(0).Because("a re-encryption never re-creates an erased key");
    await Assert.That(await service.ReadPhoneAsync(member, cancellationToken)).IsNull().Because("the erasure stands");
  }

  /// <summary>The service's documents, replaced through the real store, failing or acting at a chosen replace.</summary>
  private sealed class FailingDocuments(int failAfter) {
    public int FailAfter { get; set; } = failAfter;
    public List<SealedDocumentId> Replaced { get; } = [];
    public Func<Task>? BeforeFirstRow { get; set; }
    public Func<Task>? BeforeFirstReplace { get; set; }

    public ISubjectKeyReencryptionStore Wrap(ISubjectKeyReencryptionStore inner) => new Wrapper(this, inner);

    private sealed class Wrapper(FailingDocuments owner, ISubjectKeyReencryptionStore inner) : ISubjectKeyReencryptionStore {
      public ValueTask<IReadOnlyList<Guid>> FindStreamsAsync(IReadOnlyCollection<Guid> subjects, CancellationToken cancellationToken = default) =>
        inner.FindStreamsAsync(subjects, cancellationToken);

      public ValueTask<IReadOnlyList<SealedDocument>> ReadEventsAsync(IReadOnlyCollection<Guid> subjects, CancellationToken cancellationToken = default) =>
        inner.ReadEventsAsync(subjects, cancellationToken);

      public ValueTask<IReadOnlyList<SealedDocument>> ReadRowsAsync(string table, IReadOnlyCollection<Guid> streams, IReadOnlyCollection<Guid> subjects,
          CancellationToken cancellationToken = default) => inner.ReadRowsAsync(table, streams, subjects, cancellationToken);

      public ValueTask<IReadOnlyList<SealedDocument>> ReadSnapshotsAsync(string perspectiveName, IReadOnlyCollection<Guid> streams,
          CancellationToken cancellationToken = default) => inner.ReadSnapshotsAsync(perspectiveName, streams, cancellationToken);

      public async ValueTask<bool> ReplaceAsync(SealedDocument document, string json, CancellationToken cancellationToken = default) {
        if (owner.BeforeFirstReplace is { } first) {
          owner.BeforeFirstReplace = null;
          await first();
        }
        if (document.Id.Kind == SealedDocumentKind.Row && owner.BeforeFirstRow is { } row) {
          owner.BeforeFirstRow = null;
          await row();
        }
        if (owner.Replaced.Count >= owner.FailAfter) {
          throw new InvalidOperationException("The run was interrupted.");
        }
        var replaced = await inner.ReplaceAsync(document, json, cancellationToken);
        if (replaced) {
          owner.Replaced.Add(document.Id);
        }
        return replaced;
      }

      public ValueTask RecordAsync(SubjectKeyReencryptionRecord record, CancellationToken cancellationToken = default) =>
        inner.RecordAsync(record, cancellationToken);
    }
  }
}
