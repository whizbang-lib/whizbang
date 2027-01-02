// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Central.Client;
using Whizbang.Central.Tests;
using Whizbang.Core.DataProtection;

namespace Whizbang.Central.Integration.Tests;

/// <summary>
/// #3065: a backend migration over a real key database. Keys move from the key database's own key encryption key to a
/// vault's in bounded batches, through the operator endpoint; a migration stopped part-way resumes with what is left; reads
/// are served from both backends during the cutover and from the vault alone after it; an erasure mid-migration removes the
/// key from both and the feed records it once; a key created mid-migration is already under the vault. No key's id,
/// material or age changes.
/// </summary>
/// <code-under-test>src/Whizbang.Central/CentralKeyMigration.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central/CentralEndpoints.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PostgresSubjectKeyStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central/PostgresCentralVaultKeys.cs</code-under-test>
/// <docs>fundamentals/security/central-service#backend-migration</docs>
[Category("Integration")]
[Category("Postgres")]
public class CentralKeyMigrationTests {
  private const string DATA_CLASS = "PersonalData";
  private const string VAULT_KEK = "vault:fake-vault:https://vault.example/keys/central";
  private static readonly ProtectedIndexSlice[] _slices = [new(DATA_CLASS, "Email"), new(DATA_CLASS, null)];

  [Test]
  public async Task AMigrationStoppedPartWay_Resumes_AndEveryKeyEndsUnderTheVault_WithItsMaterialAndAgeUnchangedAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    var clock = _clock();
    var vault = new FakeVault();
    var refs = Enumerable.Range(0, 25).Select(static _ => new SubjectKeyRef(Guid.CreateVersion7(), DATA_CLASS)).ToList();
    IReadOnlyDictionary<SubjectKeyRef, SubjectKey> before;
    IReadOnlyDictionary<ProtectedIndexSlice, SubjectKey> index;
    await using (var keyDatabaseOnly = await MigrationHost.StartAsync(database, clock, localKey: true, vault: null)) {
      before = await keyDatabaseOnly.Keys.GetOrCreateManyAsync(refs);
      index = await keyDatabaseOnly.Keys.GetOrCreateIndexKeysAsync(_slices);
      await keyDatabaseOnly.EnrollAsync("orders");
    }
    var ages = await database.ScalarAsync<string>("SELECT string_agg(created_at::text, ',' ORDER BY subject_id) FROM public.wh_subjects");

    MigrationReport dryRun, first;
    await using (var migrating = await MigrationHost.StartAsync(database, clock, localKey: true, vault)) {
      dryRun = await migrating.StatusAsync();
      first = await migrating.MigrateAsync(10, null);
    }
    // Stopped here; a new instance starts the pass again and re-wraps only what is left.
    List<MigrationReport> resumed = [];
    IReadOnlyDictionary<SubjectKeyRef, SubjectKey> duringCutover;
    await using (var migrating = await MigrationHost.StartAsync(database, clock, localKey: true, vault)) {
      duringCutover = await migrating.Keys.GetManyAsync(refs);
      JsonElement? after = null;
      do {
        resumed.Add(await migrating.MigrateAsync(10, after));
        after = resumed[^1].Next;
      } while (resumed[^1].Remaining > 0 && resumed.Count < 10);
    }
    IReadOnlyDictionary<SubjectKeyRef, SubjectKey> afterwards;
    IReadOnlyDictionary<ProtectedIndexSlice, SubjectKey> indexAfterwards;
    await using (var vaultOnly = await MigrationHost.StartAsync(database, clock, localKey: false, vault)) {
      afterwards = await vaultOnly.Keys.GetManyAsync(refs);
      indexAfterwards = await vaultOnly.Keys.GetOrCreateIndexKeysAsync(_slices);
      // A token is signed with the newest signing key, made by the first host under the key database's key: it moved too.
      await using var orders = await vaultOnly.EnrollAsync("orders");
    }

    await Assert.That(dryRun.Backend).IsEqualTo("fake-vault");
    await Assert.That(dryRun.Sources).IsEquivalentTo(["key-database"]);
    await Assert.That(dryRun.KeyEncryptionKeyId).IsEqualTo(VAULT_KEK);
    await Assert.That(dryRun.Total).IsEqualTo(28L).Because("25 subject keys, two index keys and the signing key");
    await Assert.That(dryRun.Remaining).IsEqualTo(28L);
    await Assert.That(dryRun.Migrated).IsEqualTo(0L);
    await Assert.That(dryRun.DryRun).IsTrue();
    await Assert.That(first.Migrated).IsEqualTo(10L);
    await Assert.That(first.Remaining).IsEqualTo(18L);
    await Assert.That(first.Next.HasValue).IsTrue();
    await Assert.That(first.DryRun).IsFalse();
    await Assert.That(resumed.Sum(static r => r.Migrated)).IsEqualTo(18L).Because("nothing re-wrapped once is re-wrapped again");
    await Assert.That(resumed[^1].Remaining).IsEqualTo(0L);
    await Assert.That(resumed[^1].Next.HasValue).IsFalse();
    await Assert.That(_same(duringCutover, before)).IsTrue().Because("during the cutover reads are served from both backends");
    await Assert.That(_same(afterwards, before)).IsTrue().Because("after it, from the vault alone, with every key unchanged");
    foreach (var slice in _slices) {
      await Assert.That(indexAfterwards[slice].Material.ToArray()).IsEquivalentTo(index[slice].Material.ToArray());
    }
    await Assert.That(await database.ScalarAsync<long>($"SELECT count(*) FROM public.wh_subjects WHERE kek_id <> '{VAULT_KEK}'")).IsEqualTo(0L);
    await Assert.That(await database.ScalarAsync<string>("SELECT string_agg(created_at::text, ',' ORDER BY subject_id) FROM public.wh_subjects"))
      .IsEqualTo(ages).Because("a key's age is its creation, so retention still measures it after the move");
    await Assert.That(vault.Wraps + vault.Unwraps).IsLessThanOrEqualTo(3).Because("the vault is asked for its own key, never per data key");
  }

  [Test]
  public async Task AnErasureMidMigration_RemovesTheKeyFromBothBackends_AndTheFeedRecordsItOnceAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    var clock = _clock();
    var vault = new FakeVault();
    var refs = Enumerable.Range(0, 4).Select(static _ => new SubjectKeyRef(Guid.CreateVersion7(), DATA_CLASS)).OrderBy(static r => r.Subject).ToList();
    await using (var keyDatabaseOnly = await MigrationHost.StartAsync(database, clock, localKey: true, vault: null)) {
      await keyDatabaseOnly.Keys.GetOrCreateManyAsync(refs);
    }
    await using var migrating = await MigrationHost.StartAsync(database, clock, localKey: true, vault);
    await using var privacy = await migrating.EnrollAsync("privacy", CentralGrants.All);
    var client = privacy.GetRequiredService<ISubjectKeyStore>();

    var first = await migrating.MigrateAsync(2, null);
    var migratedThenErased = await client.DestroyAllAsync(refs[0].Subject);
    var erasedBeforeItsTurn = await client.DestroyAllAsync(refs[3].Subject);
    var rest = await migrating.MigrateAsync(10, first.Next);
    var erasures = await client.ReadErasuresAsync(0, 10);
    var held = await migrating.Keys.GetManyAsync(refs);

    await Assert.That(first.Migrated).IsEqualTo(2L);
    await Assert.That(migratedThenErased).IsEquivalentTo([refs[0]]);
    await Assert.That(erasedBeforeItsTurn).IsEquivalentTo([refs[3]]);
    await Assert.That(erasures.Count).IsEqualTo(2).Because("each destroy appends one erasure, whichever backend wrapped the key");
    await Assert.That(erasures[0].Removed).IsEquivalentTo([refs[0]]);
    await Assert.That(erasures[1].Removed).IsEquivalentTo([refs[3]]);
    await Assert.That(rest.Remaining).IsEqualTo(0L);
    await Assert.That(rest.Total).IsEqualTo(8L)
      .Because("two subject keys, the signing key the client's token needed, the two erasures and their audit records, and the key the vault holds");
    await Assert.That(held.Keys).IsEquivalentTo([refs[1], refs[2]]).Because("an erased key is in neither backend");
    await Assert.That(await database.CountAsync("wh_subjects")).IsEqualTo(2L);
  }

  [Test]
  public async Task AKeyCreatedMidMigration_IsWrappedUnderTheVault_AndIsNotLeftToMigrateAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    var clock = _clock();
    var refs = Enumerable.Range(0, 3).Select(static _ => new SubjectKeyRef(Guid.CreateVersion7(), DATA_CLASS)).ToList();
    await using (var keyDatabaseOnly = await MigrationHost.StartAsync(database, clock, localKey: true, vault: null)) {
      await keyDatabaseOnly.Keys.GetOrCreateManyAsync(refs);
    }
    await using var migrating = await MigrationHost.StartAsync(database, clock, localKey: true, new FakeVault());

    var first = await migrating.MigrateAsync(1, null);
    var created = new SubjectKeyRef(Guid.CreateVersion7(), DATA_CLASS);
    await migrating.Keys.GetOrCreateManyAsync([created]);
    var status = await migrating.StatusAsync();
    var createdUnder = await database.ScalarAsync<string>($"SELECT kek_id FROM public.wh_subjects WHERE subject_id = '{created.Subject}'");
    var rest = await migrating.MigrateAsync(10, first.Next);
    // A batch that names no size takes the default; with nothing left, it re-wraps nothing.
    using var idle = await migrating.Http.PostAsync(CentralRoutes.KEY_MIGRATION, new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
    var idleReport = (await idle.Content.ReadFromJsonAsync<MigrationReport>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))!;

    await Assert.That(idle.StatusCode).IsEqualTo(HttpStatusCode.OK);
    await Assert.That(idleReport.Migrated).IsEqualTo(0L);
    await Assert.That(idleReport.Next.HasValue).IsFalse();
    await Assert.That(createdUnder).IsEqualTo(VAULT_KEK);
    await Assert.That(status.Total).IsEqualTo(5L).Because("four subject keys and the key the vault holds (#3089)");
    await Assert.That(status.Remaining).IsEqualTo(2L).Because("the new key is under the vault already");
    await Assert.That(rest.Migrated).IsEqualTo(2L);
    await Assert.That(rest.Remaining).IsEqualTo(0L);
  }

  [Test]
  public async Task AKeyNoConfiguredBackendUnwraps_StopsTheBatch_NamingIt_AndABadRequestIsRefusedAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    var clock = _clock();
    await using var migrating = await MigrationHost.StartAsync(database, clock, localKey: true, new FakeVault());
    await migrating.Keys.GetOrCreateManyAsync([new SubjectKeyRef(Guid.CreateVersion7(), DATA_CLASS)]);
    await database.ExecuteAsync("UPDATE public.wh_subjects SET kek_id = 'retired-kek'");

    using var unreadable = await migrating.Http.PostAsJsonAsync(CentralRoutes.KEY_MIGRATION, new { max = 10 });
    using var zero = await migrating.Http.PostAsJsonAsync(CentralRoutes.KEY_MIGRATION, new { max = 0 });
    using var notJson = await migrating.Http.PostAsync(CentralRoutes.KEY_MIGRATION, new StringContent("nope"));

    await Assert.That(unreadable.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
    await Assert.That(await unreadable.Content.ReadAsStringAsync()).Contains("retired-kek");
    await Assert.That(zero.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    await Assert.That(notJson.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
  }

  [Test]
  public async Task TheMigrationEndpoints_NeedTheCentralServiceAsync() {
    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseTestServer();
    await using var app = builder.Build();

    await Assert.That(() => app.MapWhizbangCentralKeyMigration()).Throws<InvalidOperationException>();
  }

  [Test]
  public async Task TheMigrationEndpoints_AreExemptFromTheDatabaseAvailabilityGate_WhenTheHostHasOneAsync() {
    var exemptions = new Whizbang.Hosting.AspNet.WhizbangAvailabilityExemptions();
    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseTestServer();
    builder.Services.AddSingleton(exemptions);
    builder.Services.AddWhizbangCentral(keyDatabase: static o => {
      o.ConnectionString = "Host=central-test-unused";
      o.KeyEncryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    });
    await using var app = builder.Build();

    app.MapWhizbangCentralKeyMigration("/operators/key-migration");

    await Assert.That(exemptions.IsExempt(new Microsoft.AspNetCore.Http.PathString("/operators/key-migration"))).IsTrue();
  }

  private static FakeTimeProvider _clock() =>
    new(DateTimeOffset.Parse("2031-06-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));

  private static bool _same(IReadOnlyDictionary<SubjectKeyRef, SubjectKey> actual, IReadOnlyDictionary<SubjectKeyRef, SubjectKey> expected) =>
    actual.Count == expected.Count && expected.All(e => actual.TryGetValue(e.Key, out var key) && key.DekId == e.Value.DekId
      && key.Version == e.Value.Version && key.Material.Span.SequenceEqual(e.Value.Material.Span));
}

/// <summary>A migration report as the operator endpoint answers it.</summary>
internal sealed record MigrationReport(string Backend, IReadOnlyList<string> Sources, string KeyEncryptionKeyId, long Total, long Remaining,
  long Migrated, JsonElement? Next, bool DryRun);

/// <summary>
/// A central service over a key database with the key database's own key encryption key, a vault's, or both, and its
/// migration endpoints mapped.
/// </summary>
internal sealed class MigrationHost : IAsyncDisposable {
  private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);
  private readonly WebApplication _app;
  private readonly FakeTimeProvider _clock;

  private MigrationHost(WebApplication app, FakeTimeProvider clock) {
    _app = app;
    _clock = clock;
  }

  /// <summary>The central service's services.</summary>
  internal IServiceProvider Services => _app.Services;

  /// <summary>The central service's own key store, in process.</summary>
  internal ISubjectKeyStore Keys => _app.Services.GetRequiredService<ISubjectKeyStore>();

  internal HttpClient Http => _app.GetTestServer().CreateClient();

  internal static async Task<MigrationHost> StartAsync(KeyDatabase database, FakeTimeProvider clock, bool localKey, ICentralKeyVault? vault,
      Action<Whizbang.Data.Postgres.DataProtection.SubjectKeyDatabaseOptions>? keyDatabase = null) {
    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseTestServer();
    builder.Services.AddSingleton<TimeProvider>(clock);
    if (vault is not null) {
      builder.Services.AddSingleton(vault);
    }
    builder.Services.AddWhizbangCentral(keyDatabase: options => {
      options.ConnectionString = database.ConnectionString;
      options.KeyEncryptionKey = localKey ? database.KeyEncryptionKey : null;
      keyDatabase?.Invoke(options);
    });
    var app = builder.Build();
    app.MapWhizbangCentral();
    app.MapWhizbangCentralKeyMigration();
    await app.StartAsync();
    await app.Services.GetRequiredService<ICentralDirectory>().EnsureReadyAsync(CancellationToken.None);
    return new MigrationHost(app, clock);
  }

  internal async Task<MigrationReport> StatusAsync() =>
    (await Http.GetFromJsonAsync<MigrationReport>(CentralRoutes.KEY_MIGRATION, _json))!;

  /// <summary>The dry run as the endpoint answers it, every member included (#3089).</summary>
  internal async Task<JsonElement> StatusJsonAsync() =>
    await Http.GetFromJsonAsync<JsonElement>(CentralRoutes.KEY_MIGRATION, _json);

  internal async Task<MigrationReport> MigrateAsync(int max, JsonElement? after) {
    using var response = await Http.PostAsJsonAsync(CentralRoutes.KEY_MIGRATION, new { max, after }, _json);
    response.EnsureSuccessStatusCode();
    return (await response.Content.ReadFromJsonAsync<MigrationReport>(_json))!;
  }

  /// <summary>Enrolls <paramref name="service"/> and builds its services, which have made one call (so hold a token).</summary>
  internal async Task<ServiceProvider> EnrollAsync(string service, IReadOnlyCollection<string>? grants = null, Action<IServiceCollection>? more = null) {
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var credential = await _app.Services.GetRequiredService<ICentralEnrollment>().EnrollAsync(service, key.ExportSubjectPublicKeyInfoPem(), grants);
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:Central:Client:Address"] = "http://localhost/",
      ["Whizbang:Central:Client:Service"] = service,
      ["Whizbang:Central:Client:CredentialId"] = credential.CredentialId.ToString(),
      ["Whizbang:Central:Client:PrivateKey"] = key.ExportPkcs8PrivateKeyPem(),
      ["Whizbang:Central:Client:Timeout"] = CentralTestClient.TIMEOUT,
    }).Build());
    services.AddSingleton<TimeProvider>(_clock);
    more?.Invoke(services);
    services.AddWhizbangCentralClient();
    services.AddHttpClient(CentralRoutes.HTTP_CLIENT).ConfigurePrimaryHttpMessageHandler(() => _app.GetTestServer().CreateHandler());
    var provider = services.BuildServiceProvider();
    // A key call needs a token, which the central service signs with its current signing key.
    await provider.GetRequiredService<ISubjectKeyStore>().GetErasureSequenceAsync();
    return provider;
  }

  public ValueTask DisposeAsync() => _app.DisposeAsync();
}
