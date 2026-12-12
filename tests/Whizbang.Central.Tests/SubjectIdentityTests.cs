// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres.DataProtection;

namespace Whizbang.Central.Tests;

/// <summary>
/// #3065: pseudonymized subject ids in the key database. A row's identity is a keyed hash of the subject id under a pepper
/// kept outside the database: the same for the same subject and pepper, different under another pepper. The subject id is
/// kept sealed beside it, differently each time, so the sealed ids do not show how many subjects there are; only a holder
/// of the pepper reveals it. Retired peppers stay readable until a migration re-hashes their rows. The pepper comes from
/// configuration, or behind the central service from its vault.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/SubjectIdentity.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/SubjectKeyDatabaseOptions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central/CentralKeyProtection.cs</code-under-test>
public class SubjectIdentityTests {
  private static readonly DateTimeOffset _start = DateTimeOffset.Parse("2031-06-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

  [Test]
  public async Task AHashedIdentity_IsTheSameForASubjectAndPepper_WhileItsSealedIdIsNeverTheSame_AndOnlyThePepperRevealsItAsync() {
    var subject = Guid.CreateVersion7();
    var identity = await SubjectIdentity.LoadAsync(_source(_pepper(), "p1"), pseudonymize: true, CancellationToken.None);
    var other = await SubjectIdentity.LoadAsync(_source(_pepper(), "p1"), pseudonymize: true, CancellationToken.None);

    var stored = identity.Store(subject);
    var sealedOnce = identity.Seal(subject)!;
    var sealedTwice = identity.Seal(subject)!;

    await Assert.That(identity.PepperId).IsEqualTo("p1");
    await Assert.That(stored).IsNotEqualTo(subject);
    await Assert.That(identity.Store(subject)).IsEqualTo(stored).Because("a lookup must find the row again");
    await Assert.That(other.Store(subject)).IsNotEqualTo(stored).Because("without the pepper the hash cannot be recomputed");
    await Assert.That(Convert.ToHexString(sealedOnce)).IsNotEqualTo(Convert.ToHexString(sealedTwice))
      .Because("equal sealed ids would show which rows belong to one subject");
    await Assert.That(identity.Reveal(stored, sealedOnce)).IsEqualTo(subject);
    await Assert.That(identity.Reveal(stored, sealedTwice)).IsEqualTo(subject);
    await Assert.That(identity.Candidates(subject)).IsEquivalentTo([subject, stored]);
    await Assert.That(() => other.Reveal(stored, sealedOnce)).Throws<CryptographicException>()
      .Because("another pepper of the same id does not open it");
    sealedOnce[^1] ^= 1;
    await Assert.That(() => identity.Reveal(stored, sealedOnce)).Throws<CryptographicException>();
  }

  [Test]
  public async Task ARetiredPepper_StillMatchesAndReveals_WhileNewRowsAreHashedUnderTheCurrentOneAsync() {
    var subject = Guid.CreateVersion7();
    var old = _pepper();
    var before = await SubjectIdentity.LoadAsync(_source(old, "p1"), pseudonymize: true, CancellationToken.None);
    var options = _options(_pepper(), "p2");
    options.RetiredSubjectPeppers.Add(new RetiredSubjectPepper { Id = "p1", Pepper = Convert.ToBase64String(old) });
    var source = new ConfiguredSubjectPepperSource(options);
    var after = await SubjectIdentity.LoadAsync(source, pseudonymize: true, CancellationToken.None);

    await Assert.That(source.CurrentId).IsEqualTo("p2");
    await Assert.That(source.Ids).IsEquivalentTo(["p2", "p1"]);
    await Assert.That(after.PepperId).IsEqualTo("p2");
    await Assert.That(after.Candidates(subject)).IsEquivalentTo([subject, after.Store(subject), before.Store(subject)]);
    await Assert.That(after.Reveal(before.Store(subject), before.Seal(subject))).IsEqualTo(subject);
    await Assert.That(async () => await source.GetAsync("p0", CancellationToken.None)).Throws<CryptographicException>();
    var withoutRetired = await SubjectIdentity.LoadAsync(_source(_pepper(), "p2"), pseudonymize: true, CancellationToken.None);
    await Assert.That(() => withoutRetired.Reveal(before.Store(subject), before.Seal(subject))).Throws<CryptographicException>()
      .Because("a row hashed under a pepper no longer configured cannot be read");
  }

  [Test]
  public async Task WithoutPseudonymizing_NewRowsAreStoredAsThemselves_AndHashedRowsStayReadableAsync() {
    var subject = Guid.CreateVersion7();
    var source = _source(_pepper(), "p1");
    var on = await SubjectIdentity.LoadAsync(source, pseudonymize: true, CancellationToken.None);
    var off = await SubjectIdentity.LoadAsync(source, pseudonymize: false, CancellationToken.None);

    await Assert.That(SubjectIdentity.Plain.PepperId).IsNull();
    await Assert.That(SubjectIdentity.Plain.Store(subject)).IsEqualTo(subject);
    await Assert.That(SubjectIdentity.Plain.Seal(subject)).IsNull();
    await Assert.That(SubjectIdentity.Plain.Candidates(subject)).IsEquivalentTo([subject]);
    await Assert.That(SubjectIdentity.Plain.Reveal(subject, null)).IsEqualTo(subject);
    await Assert.That(off.PepperId).IsNull();
    await Assert.That(off.Store(subject)).IsEqualTo(subject);
    await Assert.That(off.Seal(subject)).IsNull();
    await Assert.That(off.Candidates(subject)).IsEquivalentTo([subject, on.Store(subject)])
      .Because("rows hashed before it was turned off are found until the migration stores them as themselves again");
    await Assert.That(off.Reveal(on.Store(subject), on.Seal(subject))).IsEqualTo(subject);
  }

  [Test]
  public async Task AShortPepper_OrPseudonymizingWithNoPepper_IsRefused_NamingTheSettingAsync() {
    var shortPepper = await Assert.That(async () =>
      await SubjectIdentity.LoadAsync(_source(RandomNumberGenerator.GetBytes(16), "p1"), pseudonymize: true, CancellationToken.None))
      .Throws<InvalidOperationException>();
    var noPepper = await Assert.That(() => new PostgresSubjectKeyStore(new SubjectKeyDatabaseOptions {
      ConnectionString = "Host=central-test-unused",
      KeyEncryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
      PseudonymizeSubjects = true,
    })).Throws<InvalidOperationException>();

    await Assert.That(shortPepper!.Message).Contains("32 bytes");
    await Assert.That(noPepper!.Message).Contains("SubjectPepper");
  }

  [Test]
  public async Task TheSettings_AreReadFromConfiguration_AndTheStoreTakesThePepperFromThemAsync() {
    var pepper = Convert.ToBase64String(_pepper());
    var retired = Convert.ToBase64String(_pepper());
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:DataProtection:KeyDatabase:ConnectionString"] = "Host=central-test-unused",
      ["Whizbang:DataProtection:KeyDatabase:KeyEncryptionKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
      ["Whizbang:DataProtection:KeyDatabase:PseudonymizeSubjects"] = "true",
      ["Whizbang:DataProtection:KeyDatabase:SubjectPepper"] = pepper,
      ["Whizbang:DataProtection:KeyDatabase:SubjectPepperId"] = "p2",
      ["Whizbang:DataProtection:KeyDatabase:RetiredSubjectPeppers:0:Id"] = "p1",
      ["Whizbang:DataProtection:KeyDatabase:RetiredSubjectPeppers:0:Pepper"] = retired,
    }).Build());
    services.AddWhizbangSubjectKeyDatabase();
    await using var provider = services.BuildServiceProvider();

    var options = provider.GetRequiredService<SubjectKeyDatabaseOptions>();
    var store = provider.GetRequiredService<PostgresSubjectKeyStore>();

    await Assert.That(options.PseudonymizeSubjects).IsTrue();
    await Assert.That(options.SubjectPepper!.Reveal()).IsEqualTo(pepper);
    await Assert.That(options.SubjectPepperId).IsEqualTo("p2");
    await Assert.That(options.RetiredSubjectPeppers.Single().Id).IsEqualTo("p1");
    await Assert.That(options.RetiredSubjectPeppers.Single().Pepper!.Reveal()).IsEqualTo(retired);
    await Assert.That(store.PepperSource!.Ids).IsEquivalentTo(["p2", "p1"]);
    await Assert.That(new SubjectKeyDatabaseOptions().SubjectPepperId).IsEqualTo("subject-pepper-1");
    await Assert.That(new SubjectKeyDatabaseOptions().PseudonymizeSubjects).IsFalse();
  }

  [Test]
  public async Task BehindTheCentralService_ThePepperIsTheVaults_UnlessOneIsConfigured_AndTheVaultHoldsItWrappedAsync() {
    var vault = new FakeVault();
    var catalog = new FakeVaultCatalog();
    await using var fromVault = _central(vault, catalog, pepper: null);
    await using var configured = _central(vault, new FakeVaultCatalog(), pepper: Convert.ToBase64String(_pepper()));

    var vaultSource = fromVault.GetRequiredService<PostgresSubjectKeyStore>().PepperSource!;
    var pepper = (await vaultSource.GetAsync(vaultSource.CurrentId, CancellationToken.None)).ToArray();
    using var elsewhere = new VaultSubjectPepperSource(vault, catalog, TimeSpan.FromHours(1), new FakeTimeProvider(_start));
    var samePepper = (await elsewhere.GetAsync(elsewhere.CurrentId, CancellationToken.None)).ToArray();

    await Assert.That(vaultSource.CurrentId).IsEqualTo("vault-pepper:fake-vault:https://vault.example/keys/central");
    await Assert.That(vaultSource.Ids).IsEquivalentTo([vaultSource.CurrentId]);
    await Assert.That(pepper.Length).IsEqualTo(32);
    await Assert.That(samePepper).IsEquivalentTo(pepper).Because("every instance reads the one pepper the vault wrapped");
    await Assert.That(Convert.ToHexString(catalog.Stored[vaultSource.CurrentId].WrappedKey)).DoesNotContain(Convert.ToHexString(pepper))
      .Because("the key database holds it wrapped only");
    await Assert.That(async () => await elsewhere.GetAsync("p1", CancellationToken.None)).Throws<CryptographicException>();
    await Assert.That(configured.GetRequiredService<PostgresSubjectKeyStore>().PepperSource!.CurrentId).IsEqualTo("subject-pepper-1");
  }

  private static ServiceProvider _central(FakeVault vault, FakeVaultCatalog catalog, string? pepper) {
    var services = new ServiceCollection();
    services.AddSingleton<TimeProvider>(new FakeTimeProvider(_start));
    services.AddSingleton<ICentralDirectory>(new InMemoryCentralDirectory());
    services.AddSingleton<ICentralKeyVault>(vault);
    services.AddSingleton<ICentralVaultKeyCatalog>(catalog);
    services.AddWhizbangCentral(keyDatabase: o => {
      o.ConnectionString = "Host=central-test-unused";
      o.PseudonymizeSubjects = true;
      o.SubjectPepper = pepper;
    });
    return services.BuildServiceProvider();
  }

  private static byte[] _pepper() => RandomNumberGenerator.GetBytes(32);

  private static SubjectKeyDatabaseOptions _options(byte[] pepper, string id) => new() {
    SubjectPepper = Convert.ToBase64String(pepper),
    SubjectPepperId = id,
  };

  private static ConfiguredSubjectPepperSource _source(byte[] pepper, string id) => new(_options(pepper, id));
}
