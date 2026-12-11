// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Central.Client;
using Whizbang.Core.DataProtection;
using Whizbang.Data.Postgres.DataProtection;

namespace Whizbang.Central.Integration.Tests;

/// <summary>
/// #2852: the central service's own tables, in the key database beside the keys: enrolled services, credentials (public
/// keys only), external identities, signing keys, accepted assertions and the destroy audit.
/// </summary>
/// <code-under-test>src/Whizbang.Central/PostgresCentralDirectory.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
public class CentralDirectoryTests {
  // A fixed time years from the database server's own clock, so a timestamp the directory takes from anywhere but its
  // provider shows up as a failure.
  private static readonly DateTimeOffset _start = DateTimeOffset.Parse("2031-06-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

  private static (PostgresCentralDirectory Directory, PostgresSubjectKeyStore Keys) _directory(KeyDatabase database, FakeTimeProvider? clock = null) {
    var options = new SubjectKeyDatabaseOptions();
    database.Configure(options);
    clock ??= new FakeTimeProvider(_start);
    var keys = new PostgresSubjectKeyStore(options, clock);
    return (new PostgresCentralDirectory(options, keys, clock), keys);
  }

  [Test]
  public async Task Enrollment_KeepsOnlyThePublicKey_DefaultsTheGrants_AndAnExplicitEnrollmentReplacesThemAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    var (directory, keys) = _directory(database);
    await using var ownedDirectory = directory;
    await using var ownedKeys = keys;
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    using var second = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    var first = await directory.EnrollAsync("orders", key.ExportSubjectPublicKeyInfoPem());
    var again = await directory.EnrollAsync("orders", second.ExportSubjectPublicKeyInfoPem());
    var widened = await directory.EnrollAsync("orders", second.ExportSubjectPublicKeyInfoPem(), [CentralGrants.KEYS_READ, CentralGrants.KEYS_DESTROY]);
    var found = await directory.FindCredentialAsync(first.CredentialId, CancellationToken.None);

    await Assert.That(first.Grants).IsEquivalentTo([CentralGrants.KEYS_READ, CentralGrants.KEYS_CREATE]);
    await Assert.That(again.Grants).IsEquivalentTo([CentralGrants.KEYS_READ, CentralGrants.KEYS_CREATE]);
    await Assert.That(widened.Grants).IsEquivalentTo([CentralGrants.KEYS_READ, CentralGrants.KEYS_DESTROY]);
    await Assert.That(found!.Service).IsEqualTo("orders");
    await Assert.That(found.Grants).IsEquivalentTo([CentralGrants.KEYS_READ, CentralGrants.KEYS_DESTROY]);
    await Assert.That(found.PublicKey.SequenceEqual(key.ExportSubjectPublicKeyInfo())).IsTrue();
    await Assert.That(found.Revoked).IsFalse();
    await Assert.That(await database.CountAsync("wh_central_credentials")).IsEqualTo(3);
    await Assert.That(await directory.FindCredentialAsync(Guid.CreateVersion7(), CancellationToken.None)).IsNull();
  }

  [Test]
  public async Task ARevokedCredential_IsMarked_OnceAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    var (directory, keys) = _directory(database);
    await using var ownedDirectory = directory;
    await using var ownedKeys = keys;
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var credential = await directory.EnrollAsync("orders", key.ExportSubjectPublicKeyInfoPem());

    var revoked = await directory.RevokeAsync(credential.CredentialId);
    var again = await directory.RevokeAsync(credential.CredentialId);
    var unknown = await directory.RevokeAsync(Guid.CreateVersion7());

    await Assert.That(revoked).IsTrue();
    await Assert.That(again).IsFalse();
    await Assert.That(unknown).IsFalse();
    await Assert.That((await directory.FindCredentialAsync(credential.CredentialId, CancellationToken.None))!.Revoked).IsTrue();
  }

  [Test]
  public async Task AnExternalIdentity_MapsOnlyToAnEnrolledService_AndUnmapsAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    var (directory, keys) = _directory(database);
    await using var ownedDirectory = directory;
    await using var ownedKeys = keys;
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    await directory.EnrollAsync("eraser", key.ExportSubjectPublicKeyInfoPem(), [CentralGrants.KEYS_DESTROY]);
    await directory.EnrollAsync("orders", key.ExportSubjectPublicKeyInfoPem());

    await directory.MapExternalIdentityAsync("https://login.example", "w-1", "eraser");
    var mapped = await directory.FindExternalIdentityAsync("https://login.example", "w-1", CancellationToken.None);
    await directory.MapExternalIdentityAsync("https://login.example", "w-1", "orders");
    var remapped = await directory.FindExternalIdentityAsync("https://login.example", "w-1", CancellationToken.None);
    var refused = await Assert.That(async () => await directory.MapExternalIdentityAsync("https://login.example", "w-2", "nobody"))
      .Throws<InvalidOperationException>();
    var unmapped = await directory.UnmapExternalIdentityAsync("https://login.example", "w-1");
    var unmappedAgain = await directory.UnmapExternalIdentityAsync("https://login.example", "w-1");

    await Assert.That(mapped!.Service).IsEqualTo("eraser");
    await Assert.That(mapped!.Grants).IsEquivalentTo([CentralGrants.KEYS_DESTROY]);
    await Assert.That(remapped!.Service).IsEqualTo("orders");
    await Assert.That(refused!.Message).Contains("not an enrolled service");
    await Assert.That(unmapped).IsTrue();
    await Assert.That(unmappedAgain).IsFalse();
    await Assert.That(await directory.FindExternalIdentityAsync("https://login.example", "w-1", CancellationToken.None)).IsNull();
    await Assert.That(async () => await directory.MapExternalIdentityAsync(" ", "w", "orders")).Throws<ArgumentException>();
    await Assert.That(async () => await directory.MapExternalIdentityAsync("i", " ", "orders")).Throws<ArgumentException>();
  }

  [Test]
  public async Task AnAssertion_IsAcceptedOnce_AndSigningKeysAreAddedOnlyWhenDueAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    var (directory, keys) = _directory(database);
    await using var ownedDirectory = directory;
    await using var ownedKeys = keys;
    await directory.EnsureReadyAsync(CancellationToken.None);
    await directory.EnsureReadyAsync(CancellationToken.None);
    var now = _start;
    var first = new SigningKeyRecord("k1", [1, 2], "kek", [3], now);
    var early = new SigningKeyRecord("k2", [1, 2], "kek", [3], now.AddMinutes(1));

    var accepted = await directory.RecordAssertionAsync("a-1", now.AddMinutes(2), CancellationToken.None);
    var replayed = await directory.RecordAssertionAsync("a-1", now.AddMinutes(2), CancellationToken.None);
    await directory.AddSigningKeyIfDueAsync(first, now.AddDays(-1), CancellationToken.None);
    await directory.AddSigningKeyIfDueAsync(early, now.AddDays(-1), CancellationToken.None);
    var stored = await directory.SigningKeysAsync(now.AddDays(-2), CancellationToken.None);
    var none = await directory.SigningKeysAsync(now, CancellationToken.None);

    await Assert.That(accepted).IsTrue();
    await Assert.That(replayed).IsFalse();
    await Assert.That(stored.Select(static k => k.KeyId)).IsEquivalentTo(["k1"]);
    await Assert.That(stored[0].WrappedPrivateKey).IsEquivalentTo(new byte[] { 1, 2 });
    await Assert.That(stored[0].KekId).IsEqualTo("kek");
    await Assert.That(none).IsEmpty();
  }

  [Test]
  public async Task TheDirectorysTimes_AreItsClocks_ForAuditsAndTheAssertionsItForgetsAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    var clock = new FakeTimeProvider(_start);
    var (directory, keys) = _directory(database, clock);
    await using var ownedDirectory = directory;
    await using var ownedKeys = keys;
    await directory.EnsureReadyAsync(CancellationToken.None);
    var caller = new CentralCaller("eraser", [CentralGrants.KEYS_DESTROY], "credential:x");

    await directory.RecordAssertionAsync("old", _start.AddMinutes(2), CancellationToken.None);
    var audit = await directory.BeginDestroyAsync(caller, SubjectKeySelector.ForSubject(Guid.CreateVersion7()), CancellationToken.None);
    clock.Advance(TimeSpan.FromMinutes(5));
    await directory.CompleteDestroyAsync(audit, [], CancellationToken.None);
    // An hour after it expired, an assertion's id is forgotten: it is refused for its expiry by then.
    clock.Advance(TimeSpan.FromHours(2));
    await directory.RecordAssertionAsync("new", _start.AddHours(3), CancellationToken.None);
    var forgotten = await directory.RecordAssertionAsync("old", _start.AddMinutes(2), CancellationToken.None);
    var record = (await directory.ReadDestroyAuditAsync()).Single();

    await Assert.That(forgotten).IsTrue();
    await Assert.That(record.RequestedAt).IsEqualTo(_start);
    await Assert.That(record.CompletedAt).IsEqualTo(_start.AddMinutes(5));
  }

  [Test]
  public async Task ADestroysErasureNamesItsAuditRecord_SoARecordWhoseCompletionWasLost_StillReadsWhatItRemovedAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    var clock = new FakeTimeProvider(_start);
    var (directory, keys) = _directory(database, clock);
    await using var ownedDirectory = directory;
    await using var ownedKeys = keys;
    await directory.EnsureReadyAsync(CancellationToken.None);
    var cache = new SubjectKeyCache(keys, Microsoft.Extensions.Options.Options.Create(new SubjectKeyCacheOptions()), clock);
    var destroyer = new PostgresCentralKeyDestroyer(keys, cache);
    var caller = new CentralCaller("privacy", [CentralGrants.KEYS_DESTROY], "credential:x");
    var subject = Guid.CreateVersion7();
    var personal = new SubjectKeyRef(subject, "PersonalData");
    await using (var lease = await cache.AcquireOrCreateAsync([personal])) {
      await Assert.That(lease[personal]).IsNotNull();
    }

    var lost = await directory.BeginDestroyAsync(caller, SubjectKeySelector.ForSubject(subject), CancellationToken.None);
    clock.Advance(TimeSpan.FromMinutes(1));
    var removed = await destroyer.DestroyAsync(SubjectKeySelector.ForSubject(subject), lost, CancellationToken.None);
    // The process stops here: CompleteDestroyAsync never runs for this record.
    var empty = await directory.BeginDestroyAsync(caller, SubjectKeySelector.ForSubject(subject), CancellationToken.None);
    var nothing = await destroyer.DestroyAsync(SubjectKeySelector.ForSubject(subject), empty, CancellationToken.None);
    var records = await directory.ReadDestroyAuditAsync();
    var erasure = (await keys.ReadErasuresAsync(0, 10)).Single();

    await Assert.That(removed).IsEquivalentTo([personal]);
    await Assert.That(nothing).IsEmpty();
    await Assert.That(cache.Count).IsEqualTo(0).Because("the destroy drops the keys from this instance's cache");
    var recovered = records.Single(r => r.Id == lost);
    await Assert.That(recovered.Removed).IsEquivalentTo([personal]);
    await Assert.That(recovered.ErasureSequence).IsEqualTo(erasure.Sequence);
    await Assert.That(recovered.CompletedAt).IsEqualTo(_start.AddMinutes(1));
    var unremoved = records.Single(r => r.Id == empty);
    await Assert.That(unremoved.Removed).IsNull();
    await Assert.That(unremoved.ErasureSequence.HasValue).IsFalse();
    await Assert.That(unremoved.CompletedAt.HasValue).IsFalse();
  }

  [Test]
  public async Task ADestroy_IsRecordedBeforeItRuns_AndCompletedWithTheKeysRemovedAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    var (directory, keys) = _directory(database);
    await using var ownedDirectory = directory;
    await using var ownedKeys = keys;
    await directory.EnsureReadyAsync(CancellationToken.None);
    var subject = Guid.CreateVersion7();
    var caller = new CentralCaller("eraser", [CentralGrants.KEYS_DESTROY], "credential:x");

    var pending = await directory.BeginDestroyAsync(caller, SubjectKeySelector.ForSubject(subject), CancellationToken.None);
    var completed = await directory.BeginDestroyAsync(caller, SubjectKeySelector.ForClass(subject, "PersonalData"), CancellationToken.None);
    await directory.CompleteDestroyAsync(completed, [new SubjectKeyRef(subject, "PersonalData", "Marketing")], CancellationToken.None);
    var records = await directory.ReadDestroyAuditAsync();
    var one = await directory.ReadDestroyAuditAsync(limit: 1);

    await Assert.That(records.Select(static r => r.Id)).IsEquivalentTo([completed, pending]);
    await Assert.That(records[0].Caller).IsEqualTo("eraser");
    await Assert.That(records[0].Identity).IsEqualTo("credential:x");
    await Assert.That(records[0].Removed).IsEquivalentTo([new SubjectKeyRef(subject, "PersonalData", "Marketing")]);
    await Assert.That(records[0].CompletedAt.HasValue).IsTrue();
    await Assert.That(records[0].Selector).Contains("PersonalData");
    await Assert.That(records[1].Removed).IsNull();
    await Assert.That(records[1].CompletedAt).IsNull();
    await Assert.That(one.Count).IsEqualTo(1);
  }
}
