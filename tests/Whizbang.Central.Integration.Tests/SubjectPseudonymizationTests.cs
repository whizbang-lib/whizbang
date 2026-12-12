// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Central.Client;
using Whizbang.Central.Tests;
using Whizbang.Core.DataProtection;
using Whizbang.Data.Postgres.DataProtection;
using Whizbang.Testing.Contracts;

namespace Whizbang.Central.Integration.Tests;

/// <summary>
/// #3065: pseudonymized subject ids in the key database, behind the central service. With it on, after keys are created,
/// erased on demand and swept by retention, no table of the key database holds a subject id in any form, while every
/// service still reads the feed and the audit with the real ids; with it off the same scan finds them, so the scan can
/// fail. A key database that already holds keys is converted by the backend migration in resumable batches, reading and
/// erasing rows in either form meanwhile, and a pepper rotation is the same migration. The vault can hold the pepper.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PostgresSubjectKeyStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/SubjectIdentity.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central/PostgresCentralDirectory.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central/CentralKeyMigration.cs</code-under-test>
/// <docs>fundamentals/security/subject-data-protection#pseudonymized-subject-ids</docs>
[Category("Integration")]
[Category("Postgres")]
public class SubjectPseudonymizationTests {
  private const string PERSONAL = "PersonalData";
  private const string FINANCIAL = "FinancialData";
  private const string MARKETING = "Marketing";

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task WithPseudonymizationOn_NoTableHoldsASubjectIdInAnyForm_WhileServicesReadTheRealIds_AndOffTheScanFindsThemAsync(bool on) {
    await using var database = await KeyDatabase.CreateAsync();
    var clock = _clock();
    var pepper = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    await using var central = await MigrationHost.StartAsync(database, clock, localKey: true, vault: null, o => {
      o.PseudonymizeSubjects = on;
      o.SubjectPepper = on ? pepper : null;
    });
    var erasures = new Component.Tests.ServiceErasures();
    await using var privacy = await central.EnrollAsync("privacy", CentralGrants.All, services => {
      erasures.Register(services);
      services.AddSingleton<ISubjectStreamLocator>(new NoStreams());
      services.AddWhizbangSubjectRetention(r => r.Policies.Add(new SubjectRetentionPolicy(PERSONAL, MARKETING, TimeSpan.FromDays(30))));
    });
    var keys = privacy.GetRequiredService<ISubjectKeyStore>();
    Guid a = Guid.CreateVersion7(), b = Guid.CreateVersion7(), c = Guid.CreateVersion7(), d = Guid.CreateVersion7();
    await keys.GetOrCreateManyAsync([new(a, PERSONAL), new(a, PERSONAL, MARKETING), new(b, PERSONAL), new(b, FINANCIAL),
      new(c, PERSONAL, MARKETING), new(d, PERSONAL)]);
    await keys.GetOrCreateIndexKeysAsync([new ProtectedIndexSlice(PERSONAL, "Email")]);
    clock.Advance(TimeSpan.FromDays(31));
    var held = await keys.GetOrCreateManyAsync([new(d, PERSONAL), new(d, PERSONAL, MARKETING)]);

    var subjectA = await keys.DestroyAllAsync(a);
    var classB = await keys.DestroyAsync(b, FINANCIAL);
    var described = await keys.DescribeAsync(new SubjectKeySelector { Subjects = [b, d] });
    await privacy.GetRequiredService<ISubjectRetentionSweeper>().SweepAsync();
    var progress = await privacy.GetRequiredService<SubjectErasureFollower>().PollAsync();
    var feed = await keys.ReadErasuresAsync(0, 10);
    var audit = await central.Services.GetRequiredService<ICentralEnrollment>().ReadDestroyAuditAsync();
    var stillHeld = await keys.GetManyAsync([new(d, PERSONAL), new(d, PERSONAL, MARKETING), new(b, PERSONAL)]);
    var found = await database.FindSubjectsAsync([a, b, c, d]);

    await Assert.That(subjectA).IsEquivalentTo([new SubjectKeyRef(a, PERSONAL), new SubjectKeyRef(a, PERSONAL, MARKETING)]);
    await Assert.That(classB).IsEquivalentTo([new SubjectKeyRef(b, FINANCIAL)]);
    await Assert.That(described).IsEquivalentTo([new SubjectKeyRef(b, PERSONAL), new SubjectKeyRef(d, PERSONAL), new SubjectKeyRef(d, PERSONAL, MARKETING)]);
    await Assert.That(feed.Count).IsEqualTo(3);
    await Assert.That(feed[0].Removed).IsEquivalentTo(subjectA).Because("the feed gives every follower the real ids");
    await Assert.That(feed[0].Selector.Subjects).IsEquivalentTo([a]);
    await Assert.That(feed[2].Removed).IsEquivalentTo([new SubjectKeyRef(c, PERSONAL, MARKETING)]).Because("retention erased the old key only");
    await Assert.That(feed[2].Selector.Origin).IsEqualTo(SubjectErasureOrigin.Retention);
    await Assert.That(progress.Cursor).IsEqualTo(3L);
    await Assert.That(erasures.Cascaded.SelectMany(static e => e.Removed).Select(static r => r.Subject).Distinct()).IsEquivalentTo([a, b, c]);
    var auditA = audit.Single(r => r.ErasureSequence == feed[0].Sequence);
    await Assert.That(auditA.Removed).IsEquivalentTo(subjectA).Because("the audit reads the real ids too");
    await Assert.That(auditA.Selector).Contains(a.ToString("D"));
    await Assert.That(stillHeld.Count).IsEqualTo(3);
    await Assert.That(stillHeld[new(d, PERSONAL)].Material.ToArray()).IsEquivalentTo(held[new(d, PERSONAL)].Material.ToArray());
    if (on) {
      await Assert.That(found).IsEmpty().Because("a copy of the key database alone does not say whose keys it holds");
    } else {
      await Assert.That(found).Contains("wh_subjects: uuid");
      await Assert.That(found).Contains("wh_subject_erasures: uuid");
      await Assert.That(found).Contains("wh_central_destroy_audit: uuid");
    }
  }

  [Test]
  public async Task TurningItOn_ConvertsTheKeysFeedAndAudit_InResumableBatches_ReadingAndErasingEitherFormMeanwhile_AndRotatingOrTurningItOffIsTheSameMigrationAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    var clock = _clock();
    var first = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    var second = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    var subjects = Enumerable.Range(0, 6).Select(static _ => Guid.CreateVersion7()).Order().ToList();
    List<SubjectKeyRef> refs = [.. subjects.SelectMany(static s => new[] { new SubjectKeyRef(s, PERSONAL), new SubjectKeyRef(s, PERSONAL, MARKETING) })];
    IReadOnlyDictionary<SubjectKeyRef, SubjectKey> before;
    await using (var plain = await MigrationHost.StartAsync(database, clock, localKey: true, vault: null)) {
      await using var privacy = await plain.EnrollAsync("privacy", CentralGrants.All);
      before = await privacy.GetRequiredService<ISubjectKeyStore>().GetOrCreateManyAsync(refs);
      await privacy.GetRequiredService<ISubjectKeyStore>().DestroyAllAsync(subjects[0]);
    }

    await using var converting = await MigrationHost.StartAsync(database, clock, localKey: true, vault: null, o => {
      o.PseudonymizeSubjects = true;
      o.SubjectPepper = first;
      o.SubjectPepperId = "p1";
    });
    await using var service = await converting.EnrollAsync("privacy-2", CentralGrants.All);
    var keys = service.GetRequiredService<ISubjectKeyStore>();
    var status = await converting.StatusAsync();
    var batch = await converting.MigrateAsync(4, null);
    var mixed = await keys.GetManyAsync(refs.Skip(2).ToList());
    var erasedConverted = await keys.DestroyAllAsync(subjects[1]);
    var erasedPlain = await keys.DestroyAllAsync(subjects[5]);
    var created = new SubjectKeyRef(Guid.CreateVersion7(), PERSONAL);
    await keys.GetOrCreateManyAsync([created]);
    var createdAsItself = await database.ScalarAsync<long>($"SELECT count(*) FROM public.wh_subjects WHERE subject_id = '{created.Subject}'");
    List<MigrationReport> rest = [];
    JsonElement? after = batch.Next;
    do {
      rest.Add(await converting.MigrateAsync(4, after));
      after = rest[^1].Next;
    } while (rest[^1].Remaining > 0 && rest.Count < 20);
    var foundAfterConversion = await database.FindSubjectsAsync([.. subjects, created.Subject]);
    var feed = await keys.ReadErasuresAsync(0, 10);
    var audit = await converting.Services.GetRequiredService<ICentralEnrollment>().ReadDestroyAuditAsync();

    await using var rotating = await MigrationHost.StartAsync(database, clock, localKey: true, vault: null, o => {
      o.PseudonymizeSubjects = true;
      o.SubjectPepper = second;
      o.SubjectPepperId = "p2";
      o.RetiredSubjectPeppers.Add(new RetiredSubjectPepper { Id = "p1", Pepper = first });
    });
    var rotation = await rotating.StatusAsync();
    List<MigrationReport> rotated = [];
    after = null;
    do {
      rotated.Add(await rotating.MigrateAsync(100, after));
      after = rotated[^1].Next;
    } while (rotated[^1].Remaining > 0 && rotated.Count < 20);
    await using var secondOnly = await MigrationHost.StartAsync(database, clock, localKey: true, vault: null, o => {
      o.PseudonymizeSubjects = true;
      o.SubjectPepper = second;
      o.SubjectPepperId = "p2";
    });
    var afterRotation = await secondOnly.Keys.GetManyAsync(refs.Skip(4).Take(6).ToList());
    var feedAfterRotation = await secondOnly.Keys.ReadErasuresAsync(0, 10);
    var foundAfterRotation = await database.FindSubjectsAsync([.. subjects, created.Subject]);

    // Turned off: the pepper stays configured until the same migration has stored every row as itself again.
    await using var turningOff = await MigrationHost.StartAsync(database, clock, localKey: true, vault: null, o => {
      o.SubjectPepper = second;
      o.SubjectPepperId = "p2";
    });
    List<MigrationReport> restored = [];
    after = null;
    do {
      restored.Add(await turningOff.MigrateAsync(100, after));
      after = restored[^1].Next;
    } while (restored[^1].Remaining > 0 && restored.Count < 20);
    await using var plainAgain = await MigrationHost.StartAsync(database, clock, localKey: true, vault: null);
    var afterTurningOff = await plainAgain.Keys.GetManyAsync(refs.Skip(4).Take(6).ToList());
    var feedAfterTurningOff = await plainAgain.Keys.ReadErasuresAsync(0, 10);
    var auditAfterTurningOff = await plainAgain.Services.GetRequiredService<ICentralEnrollment>().ReadDestroyAuditAsync();

    await Assert.That(status.Remaining).IsEqualTo(12L).Because("ten keys, the erasure and its audit record hold subject ids");
    await Assert.That(batch.Migrated).IsEqualTo(4L);
    await Assert.That(mixed.Count).IsEqualTo(10).Because("during the conversion keys are found in either form");
    await Assert.That(mixed.All(k => k.Value.Material.Span.SequenceEqual(before[k.Key].Material.Span))).IsTrue();
    await Assert.That(erasedConverted).IsEquivalentTo([refs[2], refs[3]]).Because("a destroy reaches a converted row");
    await Assert.That(erasedPlain).IsEquivalentTo([refs[10], refs[11]]).Because("and a row not converted yet");
    await Assert.That(createdAsItself).IsEqualTo(0L).Because("a key created during the conversion is stored hashed");
    await Assert.That(rest[^1].Remaining).IsEqualTo(0L);
    await Assert.That(foundAfterConversion).IsEmpty().Because("the keys, the feed and the audit were all converted");
    await Assert.That(feed.Select(static e => e.Removed.Select(static r => r.Subject).Distinct().Single())).IsEquivalentTo([subjects[0], subjects[1], subjects[5]]);
    await Assert.That(audit.Where(static r => r.Removed is not null).SelectMany(static r => r.Removed!).Select(static r => r.Subject).Distinct())
      .IsEquivalentTo([subjects[0], subjects[1], subjects[5]]);
    await Assert.That(rotation.Remaining).IsGreaterThan(0L).Because("every row hashed under the retired pepper is re-hashed");
    await Assert.That(rotated[^1].Remaining).IsEqualTo(0L);
    await Assert.That(afterRotation.Count).IsEqualTo(6).Because("with only the new pepper, every key is still found");
    await Assert.That(afterRotation.All(k => k.Value.Material.Span.SequenceEqual(before[k.Key].Material.Span))).IsTrue();
    await Assert.That(feedAfterRotation.Count).IsEqualTo(3);
    await Assert.That(foundAfterRotation).IsEmpty();
    await Assert.That(restored[^1].Remaining).IsEqualTo(0L);
    await Assert.That(afterTurningOff.Count).IsEqualTo(6).Because("with no pepper at all, every key is found as itself");
    await Assert.That(feedAfterTurningOff.Select(static e => e.Removed.Select(static r => r.Subject).Distinct().Single()))
      .IsEquivalentTo([subjects[0], subjects[1], subjects[5]]);
    await Assert.That(auditAfterTurningOff.Select(static r => r.Selector).Count(s => s.Contains(subjects[1].ToString("D"), StringComparison.Ordinal)))
      .IsEqualTo(1).Because("the audit's selectors are plain again");
    await Assert.That(await database.FindSubjectsAsync([subjects[2]])).IsNotEmpty().Because("turned off, ids are stored as themselves");
  }

  [Test]
  public async Task TheVault_CanHoldThePepper_SoTheKeyDatabaseHoldsItWrappedOnlyAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    var vault = new FakeVault();
    await using var central = await MigrationHost.StartAsync(database, _clock(), localKey: false, vault, o => o.PseudonymizeSubjects = true);
    await using var privacy = await central.EnrollAsync("privacy", CentralGrants.All);
    var keys = privacy.GetRequiredService<ISubjectKeyStore>();
    var subject = Guid.CreateVersion7();

    var created = await keys.GetOrCreateManyAsync([new SubjectKeyRef(subject, PERSONAL)]);
    var removed = await keys.DestroyAllAsync(subject);
    var feed = await keys.ReadErasuresAsync(0, 10);
    var pepperRows = await database.ScalarAsync<long>("SELECT count(*) FROM public.wh_central_vault_keys WHERE key_id LIKE 'vault-pepper:%'");

    await Assert.That(created.Count).IsEqualTo(1);
    await Assert.That(removed).IsEquivalentTo([new SubjectKeyRef(subject, PERSONAL)]);
    await Assert.That(feed.Single().Removed.Single().Subject).IsEqualTo(subject);
    await Assert.That(pepperRows).IsEqualTo(1L);
    await Assert.That(await database.FindSubjectsAsync([subject])).IsEmpty();
  }

  private static FakeTimeProvider _clock() =>
    new(DateTimeOffset.Parse("2031-06-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
}

/// <summary>The key store contract (#3009) over the key database with pseudonymized subject ids, used directly.</summary>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PostgresSubjectKeyStore.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
[InheritsTests]
public sealed class PseudonymizedKeyDatabaseContractTests : SubjectKeyStoreContractTests, IAsyncDisposable {
  private readonly FakeTimeProvider _clock = new(DateTimeOffset.Parse("2031-06-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
  private KeyDatabase? _database;
  private PostgresSubjectKeyStore? _store;

  protected override DateTimeOffset Now => _clock.GetUtcNow();

  protected override async Task<ISubjectKeyStore> CreateStoreAsync() {
    _database = await KeyDatabase.CreateAsync();
    _store = new PostgresSubjectKeyStore(new SubjectKeyDatabaseOptions {
      ConnectionString = _database.ConnectionString,
      KeyEncryptionKey = _database.KeyEncryptionKey,
      PseudonymizeSubjects = true,
      SubjectPepper = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
    }, _clock);
    await _store.EnsureSchemaAsync();
    return _store;
  }

  protected override Task AdvanceAsync(TimeSpan by) {
    _clock.Advance(by);
    return Task.CompletedTask;
  }

  /// <summary>Closes the store and drops its key database.</summary>
  public async ValueTask DisposeAsync() {
    if (_store is not null) {
      await _store.DisposeAsync();
    }
    if (_database is not null) {
      await _database.DisposeAsync();
    }
  }
}

/// <summary>The key store contract (#3009) over the central service whose key database pseudonymizes subject ids.</summary>
/// <code-under-test>src/Whizbang.Central.Client/CentralSubjectKeyStore.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
[InheritsTests]
public sealed class PseudonymizedCentralContractTests : SubjectKeyStoreContractTests, IAsyncDisposable {
  private readonly FakeTimeProvider _clock = new(DateTimeOffset.Parse("2031-06-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
  private KeyDatabase? _database;
  private MigrationHost? _central;
  private ServiceProvider? _service;

  protected override DateTimeOffset Now => _clock.GetUtcNow();

  protected override async Task<ISubjectKeyStore> CreateStoreAsync() {
    _database = await KeyDatabase.CreateAsync();
    _central = await MigrationHost.StartAsync(_database, _clock, localKey: true, vault: null, o => {
      o.PseudonymizeSubjects = true;
      o.SubjectPepper = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    });
    _service = await _central.EnrollAsync("contract", CentralGrants.All);
    return new CentralSubjectKeyStore(_service.GetRequiredService<IHttpClientFactory>(), _service.GetRequiredService<ICentralTokenSource>());
  }

  protected override Task AdvanceAsync(TimeSpan by) {
    _clock.Advance(by);
    return Task.CompletedTask;
  }

  /// <summary>Stops the service and the central service, and drops the key database.</summary>
  public async ValueTask DisposeAsync() {
    if (_service is not null) {
      await _service.DisposeAsync();
    }
    if (_central is not null) {
      await _central.DisposeAsync();
    }
    if (_database is not null) {
      await _database.DisposeAsync();
    }
  }
}
