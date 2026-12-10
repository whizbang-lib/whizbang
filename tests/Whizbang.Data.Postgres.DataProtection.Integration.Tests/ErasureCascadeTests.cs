// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>
/// The erasure cascade across two services that share one subject key database (#2980), locks (a) to (e) of the subject
/// data protection proposal: (a) a Sourced projection holding protected members in plaintext is rebuilt redacted and the
/// log still replays; (b) an ephemeral projection is purged; (c) a protected member reads back unreadable in both
/// services; (d) a scoped erasure leaves the subject's other slices readable; (e) a dry run changes nothing and previews
/// exactly the effect. Also: a service that was down catches up when it starts; an unreachable key store never redacts;
/// hashed lookups are cleared; snapshots are redacted, never deleted; a row keyed by another stream is found by the subjects
/// its model names; a restored archived stream is found again; each service cascades an erasure once; and the tombstone holds no
/// personal data.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectEraser.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectErasureFollower.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectErasureCascade.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PostgresSubjectErasureStore.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
public class ErasureCascadeTests {
  private const string EMAIL = "erase-me@example.com";
  private const string INTERESTS = "sailing-and-chess";
  private const string IBAN = "XX00ERASURE0000000001";
  private const string PHONE = "+1-555-0100-erase";

  private static MemberRegistered _registration(Guid member) => new() {
    MemberId = member,
    Email = EMAIL,
    Interests = INTERESTS,
    Iban = IBAN,
    Phone = PHONE,
    Region = "EU",
  };

  [Test]
  [Timeout(300_000)]
  public async Task AFullErasure_RebuildsRedacted_ClearsHashesAndSnapshots_InBothServices_AndTheLogStillReplaysAsync(CancellationToken cancellationToken) {
    await using var pair = await ErasureServices.CreatePairAsync(cancellationToken);
    var member = (Guid)TrackedGuid.New();
    await pair.RegisterInBothAsync(member, _registration(member), cancellationToken);
    var cardBefore = await pair.First.TextOfAsync<ContactCardModel>(cancellationToken);
    var entryBefore = await pair.First.TextOfAsync<DirectoryEntryModel>(cancellationToken);
    var snapshotsBefore = await pair.First.Databases.TextOfAsync("wh_perspective_snapshots", cancellationToken);
    var snapshotCountBefore = await pair.First.ScalarAsync<long>("SELECT count(*) FROM wh_perspective_snapshots", cancellationToken);

    var erased = await pair.First.Eraser.EraseSubjectAsync(member, cancellationToken: cancellationToken);
    var first = await pair.First.Follower.PollAsync(cancellationToken);
    var second = await pair.Second.Follower.PollAsync(cancellationToken);

    await Assert.That(cardBefore).Contains(EMAIL).And.Contains(IBAN).Because("the contact card stores its members as plaintext");
    await Assert.That(entryBefore).Contains("\"h\"").Because("the directory entry keeps a hashed lookup");
    await Assert.That(snapshotsBefore).Contains(EMAIL).Because("a snapshot is taken at every event");
    await Assert.That(await pair.First.ScalarAsync<long>("SELECT count(*) FROM wh_perspective_snapshots", cancellationToken))
      .IsGreaterThanOrEqualTo(snapshotCountBefore).Because("no snapshot is deleted");
    await Assert.That(erased.Keys.Select(k => k.Subject).Distinct()).IsEquivalentTo([member]);
    await Assert.That(first.Cursor).IsEqualTo(1L);
    await Assert.That(second.Cursor).IsEqualTo(1L);
    foreach (var service in pair.Both) {
      var card = await service.TextOfAsync<ContactCardModel>(cancellationToken);
      var entry = await service.TextOfAsync<DirectoryEntryModel>(cancellationToken);
      await Assert.That(card).DoesNotContain(EMAIL).And.DoesNotContain(INTERESTS).And.DoesNotContain(IBAN).And.Contains("EU");
      await Assert.That(entry).DoesNotContain("\"h\"").And.Contains("\"ct\"").And.Contains("EU");
      var snapshots = await service.Databases.TextOfAsync("wh_perspective_snapshots", cancellationToken);
      await Assert.That(snapshots).DoesNotContain(EMAIL).And.DoesNotContain(IBAN).And.DoesNotContain("\"h\"").And.Contains("EU")
        .Because("a snapshot is redacted, never deleted: what is not the subject's stays, since it may be all a truncated stream has left");
      await Assert.That(await service.ReadPhoneAsync(member, cancellationToken)).IsNull().Because("(c) the key is gone in both services");
      var tombstone = await service.Databases.TextOfAsync("wh_subject_erasure_tombstones", cancellationToken);
      await Assert.That(tombstone).DoesNotContain(member.ToString()).And.DoesNotContain(EMAIL)
        .Because("the tombstone records the erasure's shape and counts, never whose");
      var replay = await service.Services.GetRequiredService<IPerspectiveRebuilder>()
        .RebuildStreamsAsync(_contactCardName, [member], cancellationToken);
      await Assert.That(replay.Success).IsTrue().Because("(a) the log still replays structurally");
    }
  }

  [Test]
  [Timeout(300_000)]
  public async Task ARowKeyedByAnotherStream_IsFoundByTheSubjectsItsModelNames_AndItsPlaintextIsGoneAsync(CancellationToken cancellationToken) {
    await using var pair = await ErasureServices.CreatePairAsync(cancellationToken);
    var card = (Guid)TrackedGuid.New();
    var holder = (Guid)TrackedGuid.New();
    // The holder has data elsewhere, so has a key to erase; no event of this service names the holder.
    await pair.First.Services.GetRequiredService<ISubjectKeyStore>()
      .GetOrCreateManyAsync([new SubjectKeyRef(holder, Whizbang.Core.Attributes.DataClass.PersonalData)], cancellationToken);
    await pair.First.CommitAndDrainAsync(card, new CardIssued { CardId = card, HolderId = holder, HolderEmail = EMAIL, Tier = "gold" },
      applications: 1, cancellationToken);
    var table = await pair.First.Databases.TableAsync<MembershipCardModel>();
    var before = await pair.First.TextOfAsync<MembershipCardModel>(cancellationToken);
    var recorded = await pair.First.ScalarAsync<Guid[]>($"SELECT subject_ids FROM \"{table}\" WHERE id = '{card}'", cancellationToken);

    var erased = await pair.First.Eraser.EraseSubjectAsync(holder, cancellationToken: cancellationToken);
    await pair.First.Follower.PollAsync(cancellationToken);
    var redacted = await pair.First.ScalarAsync<int>("SELECT rows_redacted FROM wh_subject_erasure_tombstones", cancellationToken);

    await Assert.That(before).Contains(EMAIL).Because("the card stores the holder's email as plaintext");
    await Assert.That(recorded).IsEquivalentTo([holder]).Because("every save records the subjects the model names, in the row");
    await Assert.That(erased.Streams).IsEmpty().Because("no event of this service names the holder");
    await Assert.That(redacted).IsEqualTo(1);
    await Assert.That(await pair.First.TextOfAsync<MembershipCardModel>(cancellationToken)).DoesNotContain(EMAIL).And.Contains("gold");
  }

  [Test]
  [Timeout(300_000)]
  public async Task ARowWhoseSubjectIsAPhysicalField_RecordsItFromTheColumn_AndItsPlaintextIsGoneAsync(CancellationToken cancellationToken) {
    await using var pair = await ErasureServices.CreatePairAsync(cancellationToken);
    var badge = (Guid)TrackedGuid.New();
    var owner = (Guid)TrackedGuid.New();
    await pair.First.Services.GetRequiredService<ISubjectKeyStore>()
      .GetOrCreateManyAsync([new SubjectKeyRef(owner, Whizbang.Core.Attributes.DataClass.PersonalData)], cancellationToken);
    await pair.First.CommitAndDrainAsync(badge, new BadgeIssued { BadgeId = badge, OwnerId = owner, OwnerName = EMAIL, Level = "bronze" },
      applications: 1, cancellationToken);
    var table = await pair.First.Databases.TableAsync<BadgeModel>();
    var before = await pair.First.TextOfAsync<BadgeModel>(cancellationToken);
    var recorded = await pair.First.ScalarAsync<Guid[]>($"SELECT subject_ids FROM \"{table}\" WHERE id = '{badge}'", cancellationToken);

    await pair.First.Eraser.EraseSubjectAsync(owner, cancellationToken: cancellationToken);
    await pair.First.Follower.PollAsync(cancellationToken);

    await Assert.That(before).Contains(EMAIL).And.DoesNotContain($"\"OwnerId\": \"{owner}\"")
      .Because("the owner is stored only in its column, not in the document");
    await Assert.That(recorded).IsEquivalentTo([owner]).Because("the row records the subject its physical column holds");
    await Assert.That(await pair.First.TextOfAsync<BadgeModel>(cancellationToken)).DoesNotContain(EMAIL).And.Contains("bronze");
    await Assert.That(await pair.First.Databases.TextOfAsync("wh_perspective_snapshots", cancellationToken)).DoesNotContain(EMAIL);
  }

  [Test]
  [Timeout(300_000)]
  public async Task ABlueGreenShadowTable_RecordsSubjectsFromCreation_AndKeepsTheTriggerThroughTheSwapAsync(CancellationToken cancellationToken) {
    await using var pair = await ErasureServices.CreatePairAsync(cancellationToken);
    var card = (Guid)TrackedGuid.New();
    var holder = (Guid)TrackedGuid.New();
    await pair.First.CommitAndDrainAsync(card, new CardIssued { CardId = card, HolderId = holder, HolderEmail = EMAIL, Tier = "gold" },
      applications: 1, cancellationToken);
    var live = await pair.First.Databases.TableAsync<MembershipCardModel>();
    var swapper = new Whizbang.Data.Postgres.Perspectives.PostgresPerspectiveTableSwapper(async ct => {
      var connection = new NpgsqlConnection(pair.First.Databases.ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, schema: null);

    var shadow = await swapper.CreateShadowAsync(live, cancellationToken);
    // The rebuild's replay writes the shadow: a row it writes records its subjects as the live table's rows do.
    await pair.First.ExecuteAsync($"INSERT INTO \"{shadow}\" SELECT * FROM \"{live}\"", cancellationToken);
    await pair.First.ExecuteAsync($"UPDATE \"{shadow}\" SET data = data, subject_ids = NULL", cancellationToken);
    var inShadow = await pair.First.ScalarAsync<Guid[]>($"SELECT subject_ids FROM \"{shadow}\" WHERE id = '{card}'", cancellationToken);
    await swapper.SwapAsync(new Whizbang.Core.Perspectives.PerspectiveTableSwap(live, shadow, KeepPrevious: false, TimeSpan.FromSeconds(30)),
      _ => Task.CompletedTask, cancellationToken);
    await pair.First.ExecuteAsync($"UPDATE \"{live}\" SET data = data, subject_ids = NULL", cancellationToken);
    var afterSwap = await pair.First.ScalarAsync<Guid[]>($"SELECT subject_ids FROM \"{live}\" WHERE id = '{card}'", cancellationToken);
    var indexes = await pair.First.ScalarAsync<long>(
      $"SELECT count(*) FROM pg_indexes WHERE tablename = '{live}' AND indexdef LIKE '%gin (subject_ids)%'", cancellationToken);

    await Assert.That(inShadow).IsEquivalentTo([holder]).Because("the shadow carries the trigger from its creation");
    await Assert.That(afterSwap).IsEquivalentTo([holder]).Because("the swapped-in table keeps the trigger");
    await Assert.That(indexes).IsEqualTo(1L).Because("the shadow takes the live table's index, never a second one");
  }

  [Test]
  [Timeout(300_000)]
  public async Task RowsWrittenBeforeTheColumn_AreFilledInBatches_WhenTheStepRunsAsync(CancellationToken cancellationToken) {
    await using var pair = await ErasureServices.CreatePairAsync(cancellationToken);
    var holders = new List<Guid>();
    for (var i = 0; i < 3; i++) {
      var card = (Guid)TrackedGuid.New();
      var holder = (Guid)TrackedGuid.New();
      holders.Add(holder);
      await pair.First.CommitAndDrainAsync(card, new CardIssued { CardId = card, HolderId = holder, HolderEmail = EMAIL, Tier = "silver" },
        applications: 1, cancellationToken);
    }
    var table = await pair.First.Databases.TableAsync<MembershipCardModel>();
    // As a row written before the column existed: no subjects recorded (the trigger fires on writes of the document only).
    await pair.First.ExecuteAsync($"UPDATE \"{table}\" SET subject_ids = NULL", cancellationToken);
    var cleared = await pair.First.ScalarAsync<long>($"SELECT count(*) FROM \"{table}\" WHERE subject_ids IS NULL", cancellationToken);

    var report = await new PerspectiveSubjectIdsStartupStep(async ct => {
      var connection = new NpgsqlConnection(pair.First.Databases.ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, schema: null).ExecuteAsync(cancellationToken);
    var recorded = await pair.First.ScalarAsync<Guid[]>(
      $"SELECT array_agg(s ORDER BY s) FROM \"{table}\", unnest(subject_ids) AS s", cancellationToken);

    await Assert.That(cleared).IsEqualTo(3L);
    await Assert.That(report.Outcome).IsEqualTo(Whizbang.Core.Startup.StartupStepOutcome.Completed);
    await Assert.That(recorded).IsEquivalentTo(holders.Order());
  }

  [Test]
  [Timeout(300_000)]
  public async Task ARestoredArchivedStream_NamesItsSubjectsAgain_SoTheCascadeReachesItAsync(CancellationToken cancellationToken) {
    await using var pair = await ErasureServices.CreatePairAsync(cancellationToken);
    var member = (Guid)TrackedGuid.New();
    await pair.First.CommitAndDrainAsync(member, _registration(member), cancellationToken);
    var archive = new PostgresTableArchiveStore(async ct => {
      var connection = new NpgsqlConnection(pair.First.Databases.ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    });
    var archived = await archive.WriteAsync(Whizbang.Core.Archival.ArchiveBatch.WholeStream(member), cancellationToken);
    var restored = await archive.RestoreAsync(member, cancellationToken);
    var subjects = await pair.First.ScalarAsync<Guid[]>(
      $"SELECT subject_ids FROM wh_event_store WHERE stream_id = '{member}' LIMIT 1", cancellationToken);

    var erased = await pair.First.Eraser.EraseSubjectAsync(member, cancellationToken: cancellationToken);
    await pair.First.Follower.PollAsync(cancellationToken);

    var again = await archive.RestoreAsync(member, cancellationToken);

    await Assert.That(again.Status).IsNotEqualTo(Whizbang.Core.Archival.ArchiveStatus.RESTORED)
      .Because("a stream with nothing archived restores nothing and names nothing");
    await Assert.That(archived.Archived).IsTrue();
    await Assert.That(restored.Status).IsEqualTo(Whizbang.Core.Archival.ArchiveStatus.RESTORED);
    await Assert.That(subjects).IsEquivalentTo([member]).Because("a restore takes the subjects back out of the events' metadata (ds)");
    await Assert.That(erased.Streams).IsEquivalentTo([member]);
    await Assert.That(await pair.First.TextOfAsync<ContactCardModel>(cancellationToken)).DoesNotContain(EMAIL);
  }

  [Test]
  [Timeout(300_000)]
  public async Task AScopedErasure_LeavesTheSubjectsOtherSlicesReadableAsync(CancellationToken cancellationToken) {
    await using var pair = await ErasureServices.CreatePairAsync(cancellationToken);
    var member = (Guid)TrackedGuid.New();
    await pair.RegisterInBothAsync(member, _registration(member), cancellationToken);

    await pair.First.Eraser.EraseSubjectPurposeAsync(member, Whizbang.Core.Attributes.DataClass.PersonalData, "Marketing",
      cancellationToken: cancellationToken);
    await pair.PollBothAsync(cancellationToken);
    var afterConsent = await pair.Second.TextOfAsync<ContactCardModel>(cancellationToken);
    await pair.First.Eraser.EraseSubjectClassAsync(member, Whizbang.Core.Attributes.DataClass.PersonalData,
      cancellationToken: cancellationToken);
    await pair.PollBothAsync(cancellationToken);
    var afterPersonal = await pair.Second.TextOfAsync<ContactCardModel>(cancellationToken);

    await Assert.That(afterConsent).DoesNotContain(INTERESTS).And.Contains(EMAIL).And.Contains(IBAN)
      .Because("(d) a withdrawn consent keeps the rest of the personal data");
    await Assert.That(afterPersonal).DoesNotContain(EMAIL).And.Contains(IBAN)
      .Because("(d) erasing personal data keeps the financial data under its retention obligation");
  }

  [Test]
  [Timeout(300_000)]
  public async Task ADryRun_ChangesNothing_AndPreviewsExactlyWhatTheErasureRemovesAsync(CancellationToken cancellationToken) {
    await using var pair = await ErasureServices.CreatePairAsync(cancellationToken);
    var member = (Guid)TrackedGuid.New();
    var bystander = (Guid)TrackedGuid.New();
    await pair.RegisterInBothAsync(member, _registration(member), cancellationToken);
    await pair.RegisterInBothAsync(bystander, _registration(bystander), cancellationToken);
    var cardBefore = await pair.First.TextOfAsync<ContactCardModel>(cancellationToken);

    var preview = await pair.First.Eraser.EraseSubjectAsync(member, dryRun: true, cancellationToken);
    var afterPreview = await pair.PollBothAsync(cancellationToken);
    var cardAfterPreview = await pair.First.TextOfAsync<ContactCardModel>(cancellationToken);
    var effect = await pair.First.Eraser.EraseSubjectAsync(member, cancellationToken: cancellationToken);
    await pair.PollBothAsync(cancellationToken);
    var located = await pair.First.ScalarAsync<int>("SELECT streams_located FROM wh_subject_erasure_tombstones", cancellationToken);
    var keysRemoved = await pair.First.ScalarAsync<int>("SELECT keys_removed FROM wh_subject_erasure_tombstones", cancellationToken);

    await Assert.That(afterPreview.Head).IsEqualTo(0L).Because("(e) a dry run appends nothing to the feed");
    await Assert.That(cardAfterPreview).IsEqualTo(cardBefore);
    await Assert.That(preview.Keys).IsEquivalentTo(effect.Keys);
    await Assert.That(preview.Streams).IsEquivalentTo(effect.Streams);
    await Assert.That(preview.Streams).IsEquivalentTo([member]);
    await Assert.That(located).IsEqualTo(preview.Streams.Count);
    await Assert.That(keysRemoved).IsEqualTo(preview.Keys.Count);
    await Assert.That(await pair.First.TextOfAsync<ContactCardModel>(cancellationToken)).Contains(EMAIL)
      .Because("the bystander's card is untouched");
  }

  [Test]
  [Timeout(300_000)]
  public async Task AnEphemeralProjection_IsPurgedAsync(CancellationToken cancellationToken) {
    await using var pair = await ErasureServices.CreatePairAsync(cancellationToken);
    var member = (Guid)TrackedGuid.New();
    await pair.RegisterInBothAsync(member, _registration(member), cancellationToken);
    // The stream's events are ephemeral (EventFlags.Ephemeral): a state-based stream, which no rebuild can replay.
    await pair.First.ExecuteAsync($"UPDATE wh_event_store SET flags = flags | 8 WHERE stream_id = '{member}'", cancellationToken);

    await pair.First.Eraser.EraseSubjectAsync(member, cancellationToken: cancellationToken);
    await pair.First.Follower.PollAsync(cancellationToken);
    var purged = await pair.First.ScalarAsync<int>("SELECT rows_purged FROM wh_subject_erasure_tombstones", cancellationToken);

    await Assert.That(purged).IsEqualTo(2).Because("(b) both projections' rows of the ephemeral stream are purged");
    await Assert.That(await pair.First.TextOfAsync<ContactCardModel>(cancellationToken)).IsEmpty();
    await Assert.That(await pair.First.TextOfAsync<DirectoryEntryModel>(cancellationToken)).IsEmpty();
  }

  [Test]
  [Timeout(300_000)]
  public async Task AServiceThatWasDown_CatchesUpWhenItStarts_AndCascadesAsync(CancellationToken cancellationToken) {
    await using var pair = await ErasureServices.CreatePairAsync(cancellationToken);
    var member = (Guid)TrackedGuid.New();
    await pair.RegisterInBothAsync(member, _registration(member), cancellationToken);

    // The second service is down: its instance stops, and the erasure happens without it.
    await pair.Second.StopAsync();
    await pair.First.Eraser.EraseSubjectAsync(member, cancellationToken: cancellationToken);
    await pair.First.Follower.PollAsync(cancellationToken);
    var whileDown = await pair.Second.TextOfAsync<ContactCardModel>(cancellationToken);
    // It starts again: a new instance, nothing cached, its cursor where it left it.
    var restarted = await ErasureService.StartAsync(pair.Second.Databases, cancellationToken);
    await using (restarted) {
      var caughtUp = await restarted.Follower.PollAsync(cancellationToken);

      await Assert.That(whileDown).Contains(EMAIL);
      await Assert.That(caughtUp.Cursor).IsEqualTo(1L);
      await Assert.That(await restarted.TextOfAsync<ContactCardModel>(cancellationToken)).DoesNotContain(EMAIL);
    }
  }

  [Test]
  [Timeout(300_000)]
  public async Task AnUnreachableKeyStore_NeverRedacts_AndTheCascadeRunsOnceItAnswersAsync(CancellationToken cancellationToken) {
    await using var pair = await ErasureServices.CreatePairAsync(cancellationToken);
    var member = (Guid)TrackedGuid.New();
    await pair.RegisterInBothAsync(member, _registration(member), cancellationToken);
    var outage = new KeyStoreOutage();
    var unreachable = await ErasureService.StartAsync(pair.Second.Databases, cancellationToken, store => outage.Wrap(store));

    await using (unreachable) {
      await pair.First.Eraser.EraseSubjectAsync(member, cancellationToken: cancellationToken);
      outage.Down = true;
      await Assert.That(async () => await unreachable.Follower.PollAsync(cancellationToken)).Throws<TimeoutException>();
      var whileUnreachable = await unreachable.TextOfAsync<ContactCardModel>(cancellationToken);
      var cursorWhileUnreachable = await unreachable.ScalarAsync<long>("SELECT sequence FROM wh_subject_erasure_cursor", cancellationToken);
      outage.Down = false;
      var answered = await unreachable.Follower.PollAsync(cancellationToken);

      await Assert.That(whileUnreachable).Contains(EMAIL).Because("a key the store cannot answer for is never treated as erased");
      await Assert.That(cursorWhileUnreachable).IsEqualTo(0L);
      await Assert.That(answered.Cursor).IsEqualTo(1L);
      await Assert.That(await unreachable.TextOfAsync<ContactCardModel>(cancellationToken)).DoesNotContain(EMAIL);
    }
  }

  [Test]
  [Timeout(300_000)]
  public async Task AnUnreachableKeyStore_HoldsTheDrain_AndNeverWritesARedactedRowAsync(CancellationToken cancellationToken) {
    await using var pair = await ErasureServices.CreatePairAsync(cancellationToken);
    var member = (Guid)TrackedGuid.New();
    await pair.First.CommitAndDrainAsync(member, _registration(member), cancellationToken);
    await pair.Second.StopAsync();
    var outage = new KeyStoreOutage();
    var unreachable = await ErasureService.StartAsync(pair.Second.Databases, cancellationToken, store => outage.Wrap(store), withWorkers: true);

    await using (unreachable) {
      outage.Down = true;
      var askedTwice = outage.Rejections.WaitAsync(rejections => rejections.Count >= 2, cancellationToken);
      await unreachable.CommitAsync(member, _registration(member), pair.First.Services, cancellationToken);
      // The drain asked for the event's keys, was refused, and came back for them: the stream is held, not given up.
      await askedTwice;

      await Assert.That(await unreachable.TextOfAsync<ContactCardModel>(cancellationToken)).IsEmpty()
        .Because("a key the store cannot answer for holds the stream; it is never read as erased and projected redacted");
      await Assert.That(await unreachable.TextOfAsync<DirectoryEntryModel>(cancellationToken)).IsEmpty();
    }
  }

  [Test]
  [Timeout(300_000)]
  public async Task TwoInstancesOfAService_CascadeEachErasureOnce_AndBothDropTheKeysAsync(CancellationToken cancellationToken) {
    await using var pair = await ErasureServices.CreatePairAsync(cancellationToken);
    var member = (Guid)TrackedGuid.New();
    await pair.RegisterInBothAsync(member, _registration(member), cancellationToken);
    var sibling = await ErasureService.StartAsync(pair.First.Databases, cancellationToken);

    await using (sibling) {
      await pair.First.Eraser.EraseSubjectAsync(member, cancellationToken: cancellationToken);
      // The sibling holds the service's claim: the first instance drops the keys and cascades nothing.
      var held = await sibling.Services.GetRequiredService<ISubjectErasureLedger>().TryClaimAsync(cancellationToken);
      var whileHeld = await pair.First.Follower.PollAsync(cancellationToken);
      await held!.DisposeAsync();
      var siblingPoll = await sibling.Follower.PollAsync(cancellationToken);
      var firstAgain = await pair.First.Follower.PollAsync(cancellationToken);
      var tombstones = await pair.First.ScalarAsync<long>("SELECT count(*) FROM wh_subject_erasure_tombstones", cancellationToken);

      await Assert.That(whileHeld.EvictedThrough).IsEqualTo(1L);
      await Assert.That(whileHeld.Cursor).IsEqualTo(0L);
      await Assert.That(siblingPoll.Cursor).IsEqualTo(1L);
      await Assert.That(firstAgain.Cursor).IsEqualTo(1L);
      await Assert.That(tombstones).IsEqualTo(1L);
    }
  }

  private static string _contactCardName => Whizbang.Core.TypeNameFormatter.GetPerspectiveName(typeof(ContactCardPerspective));

  /// <summary>Wraps a key store so it can be made unreachable: every call times out while it is down.</summary>
  private sealed class KeyStoreOutage {
    public bool Down { get; set; }

    /// <summary>Every call refused while down.</summary>
    public Recorder<string> Rejections { get; } = new();

    public ISubjectKeyStore Wrap(ISubjectKeyStore inner) => new Store(this, inner);

    private sealed class Store(KeyStoreOutage outage, ISubjectKeyStore inner) : ISubjectKeyStore {
      private T _up<T>(Func<T> call, [System.Runtime.CompilerServices.CallerMemberName] string caller = "") {
        if (!outage.Down) {
          return call();
        }
        outage.Rejections.Add(caller);
        throw new TimeoutException("the key store did not answer");
      }

      public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetOrCreateManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
        _up(() => inner.GetOrCreateManyAsync(refs, cancellationToken));

      public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
        _up(() => inner.GetManyAsync(refs, cancellationToken));

      public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
        _up(() => inner.GetManyAsync(selector, cancellationToken));

      public ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
        _up(() => inner.DescribeAsync(selector, cancellationToken));

      public ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) =>
        _up(() => inner.DestroyManyAsync(selector, dryRun, cancellationToken));

      public ValueTask<long> GetErasureSequenceAsync(CancellationToken cancellationToken = default) =>
        _up(() => inner.GetErasureSequenceAsync(cancellationToken));

      public ValueTask<IReadOnlyList<SubjectErasure>> ReadErasuresAsync(long afterSequence, int max, CancellationToken cancellationToken = default) =>
        _up(() => inner.ReadErasuresAsync(afterSequence, max, cancellationToken));

      public ValueTask<IReadOnlyDictionary<ProtectedIndexSlice, SubjectKey>> GetOrCreateIndexKeysAsync(
          IReadOnlyCollection<ProtectedIndexSlice> slices, CancellationToken cancellationToken = default) =>
        _up(() => inner.GetOrCreateIndexKeysAsync(slices, cancellationToken));
    }
  }
}
