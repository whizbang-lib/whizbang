// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Startup;
using Whizbang.Data.Postgres.DataProtection;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.Dapper.Postgres.Tests.DataProtection;

/// <summary>
/// #3089: rotating the key database's key encryption key. A new key is configured with the old one kept as retired: every
/// key stays readable under both, the re-wrap moves every subject key and index key under the new one in bounded,
/// resumable batches, and the status counts keys by the key encryption key they are under. Retiring the old key while a key
/// is still under it is refused at startup, naming it and how many keys it still wraps.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PostgresSubjectKeyStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/SubjectKeyDatabaseOptions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/SubjectKeyDatabaseStartupStep.cs</code-under-test>
/// <docs>fundamentals/security/subject-data-protection#rotating-the-key-encryption-key</docs>
[Category("Integration")]
[Category("Postgres")]
public class PostgresKeyEncryptionKeyRotationTests {
  private static readonly string _first = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
  private static readonly string _second = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
  private string? _keyDatabaseName;
  private string _keyConnectionString = null!;

  [Before(Test)]
  public async Task CreateKeyDatabaseAsync() {
    await SharedPostgresContainer.InitializeAsync();
    var database = await PerTestDatabaseFactory.CreateAsync("kekrotation");
    _keyDatabaseName = database.Name;
    _keyConnectionString = database.ConnectionString;
  }

  [After(Test)]
  public async Task DropKeyDatabaseAsync() {
    if (_keyDatabaseName is not null) {
      NpgsqlConnection.ClearAllPools();
      await PerTestDatabaseFactory.DropAsync(_keyDatabaseName);
    }
  }

  // The first key encryption key alone; the second with the first retired; the second alone.
  private PostgresSubjectKeyStore _underFirst() => new(new SubjectKeyDatabaseOptions {
    ConnectionString = _keyConnectionString,
    KeyEncryptionKey = _first,
    KeyEncryptionKeyId = "kek-1",
  });

  private PostgresSubjectKeyStore _rotating() {
    var options = new SubjectKeyDatabaseOptions { ConnectionString = _keyConnectionString, KeyEncryptionKey = _second, KeyEncryptionKeyId = "kek-2" };
    options.RetiredKeyEncryptionKeys.Add(new RetiredKeyEncryptionKey { Id = "kek-1", Key = _first });
    return new PostgresSubjectKeyStore(options);
  }

  private PostgresSubjectKeyStore _underSecond() => new(new SubjectKeyDatabaseOptions {
    ConnectionString = _keyConnectionString,
    KeyEncryptionKey = _second,
    KeyEncryptionKeyId = "kek-2",
  });

  [Test]
  public async Task ANewKeyEncryptionKey_KeepsEveryKeyReadable_AndTheReWrapMovesThemUnderIt_InResumableBatchesAsync() {
    var refs = Enumerable.Range(0, 5).Select(static _ => new SubjectKeyRef(Guid.CreateVersion7(), DataClass.PersonalData)).ToList();
    IReadOnlyDictionary<SubjectKeyRef, SubjectKey> before;
    await using (var first = _underFirst()) {
      await first.EnsureSchemaAsync();
      before = await first.GetOrCreateManyAsync(refs);
      await first.GetOrCreateIndexKeysAsync([new ProtectedIndexSlice(DataClass.PersonalData, "Email")]);
    }

    await using var rotating = _rotating();
    var during = await rotating.GetManyAsync(refs);
    var created = await rotating.GetOrCreateManyAsync([new SubjectKeyRef(Guid.CreateVersion7(), DataClass.PersonalData)]);
    var statusBefore = await rotating.GetRewrapStatusAsync();
    var firstBatch = await rotating.RewrapAsync(3);
    // Stopped here: a pass started again re-wraps only what is left.
    var secondPass = await rotating.RewrapAsync(100);
    var statusAfter = await rotating.GetRewrapStatusAsync();
    await using var second = _underSecond();
    var after = await second.GetManyAsync(refs);

    await Assert.That(statusBefore.KeyEncryptionKeyId).IsEqualTo("kek-2");
    await Assert.That(statusBefore.ByKeyEncryptionKey["kek-1"]).IsEqualTo(6L).Because("five subject keys and an index key");
    await Assert.That(statusBefore.ByKeyEncryptionKey["kek-2"]).IsEqualTo(1L).Because("a key created during the rotation is under the new one");
    await Assert.That(statusBefore.KeysRemaining + statusBefore.IndexKeysRemaining).IsEqualTo(6L);
    await Assert.That(firstBatch.Rewrapped).IsEqualTo(3);
    await Assert.That(secondPass.Rewrapped).IsEqualTo(3).Because("two subject keys and the index key are left, and none twice");
    await Assert.That(statusAfter.ByKeyEncryptionKey.Keys).IsEquivalentTo(["kek-2"]);
    await Assert.That(statusAfter.ByKeyEncryptionKey["kek-2"]).IsEqualTo(7L);
    await Assert.That(created.Count).IsEqualTo(1);
    foreach (var reference in refs) {
      await Assert.That(during[reference].Material.Span.SequenceEqual(before[reference].Material.Span)).IsTrue()
        .Because("during the rotation a key under the retired key encryption key still reads");
      await Assert.That(after[reference].Material.Span.SequenceEqual(before[reference].Material.Span)).IsTrue()
        .Because("after it the new key encryption key alone reads every key, its material unchanged");
      await Assert.That(after[reference].DekId).IsEqualTo(before[reference].DekId);
    }
  }

  [Test]
  public async Task RetiringAKeyEncryptionKey_WhileAKeyIsStillUnderIt_IsRefusedAtStartup_NamingItAndTheCountAsync() {
    await using (var first = _underFirst()) {
      await first.EnsureSchemaAsync();
      await first.GetOrCreateManyAsync([new SubjectKeyRef(Guid.CreateVersion7(), DataClass.PersonalData),
        new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Financial)]);
    }

    await using (var retiredTooEarly = _underSecond()) {
      var refused = await Assert.That(async () => await new SubjectKeyDatabaseStartupStep(retiredTooEarly, null).ExecuteAsync(CancellationToken.None))
        .Throws<SubjectKeyEncryptionKeyRetiredException>();
      await Assert.That(refused!.Message).Contains("'kek-1'");
      await Assert.That(refused.Message).Contains("2 key(s)");
      await Assert.That(refused.KeyEncryptionKeyId).IsEqualTo("kek-1");
      await Assert.That(refused.Keys).IsEqualTo(2L);
    }
    await using (var rotating = _rotating()) {
      var report = await new SubjectKeyDatabaseStartupStep(rotating, null).ExecuteAsync(CancellationToken.None);
      await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Completed).Because("the retired key is still configured");
      await rotating.RewrapAsync(100);
    }
    await using var retiredInTime = _underSecond();
    var afterMigration = await new SubjectKeyDatabaseStartupStep(retiredInTime, null).ExecuteAsync(CancellationToken.None);

    await Assert.That(afterMigration.Outcome).IsEqualTo(StartupStepOutcome.Completed)
      .Because("once the status shows no key under it, the old key encryption key can go");
  }

  [Test]
  public async Task AnIndexKeyAloneUnderARetiredKeyEncryptionKey_IsFoundToo_AndARetiredKeyStillConfiguredIsProbedAsync() {
    await using (var first = _underFirst()) {
      await first.EnsureSchemaAsync();
      await first.GetOrCreateIndexKeysAsync([new ProtectedIndexSlice(DataClass.PersonalData, "Contact")]);
    }

    await using (var rotating = _rotating()) {
      await rotating.EnsureSchemaAsync();
      await rotating.VerifyKeyEncryptionKeysAsync();
    }
    await using var retiredTooEarly = _underSecond();
    var refused = await Assert.That(async () => await retiredTooEarly.VerifyKeyEncryptionKeysAsync())
      .Throws<SubjectKeyEncryptionKeyRetiredException>();

    await Assert.That(refused!.KeyEncryptionKeyId).IsEqualTo("kek-1");
    await Assert.That(refused.Keys).IsEqualTo(1L);
  }

  /// <summary>
  /// #3089: as the registration builds it, the store counts what each re-wrap batch moves on the service's meters, and
  /// measures when the oldest key still held was wrapped, at startup and with each status, on the store's clock.
  /// </summary>
  [Test]
  public async Task TheReWrap_IsCounted_AndTheOldestWrapInUse_IsMeasuredAtStartupAndWithTheStatusAsync() {
    var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    var created = clock.GetUtcNow();
    await using (var first = _underFirst()) {
      await first.EnsureSchemaAsync();
    }
    await using var provider = _provider(clock, rotated: false);
    var keys = provider.GetRequiredService<PostgresSubjectKeyStore>();
    await keys.GetOrCreateManyAsync([new SubjectKeyRef(Guid.CreateVersion7(), DataClass.PersonalData)]);
    await keys.GetOrCreateIndexKeysAsync([new ProtectedIndexSlice(DataClass.PersonalData, null)]);
    var metrics = provider.GetRequiredService<SubjectDataProtectionMetrics>();
    var emptyAtStart = metrics.OldestWrapAt;
    clock.Advance(TimeSpan.FromDays(10));

    await using var rotatedProvider = _provider(clock, rotated: true);
    var rotating = rotatedProvider.GetRequiredService<PostgresSubjectKeyStore>();
    var rotatingMetrics = rotatedProvider.GetRequiredService<SubjectDataProtectionMetrics>();
    await new SubjectKeyDatabaseStartupStep(rotating, null).ExecuteAsync(CancellationToken.None);
    var atStartup = rotatingMetrics.OldestWrapAt;
    clock.Advance(TimeSpan.FromDays(1));
    var batch = await rotating.RewrapAsync(100);
    await rotating.GetRewrapStatusAsync();

    await Assert.That(emptyAtStart).IsNull().Because("nothing was measured yet");
    await Assert.That(atStartup).IsEqualTo(created).Because("the oldest key was wrapped when it was created, ten days before");
    await Assert.That(batch.Rewrapped).IsEqualTo(2);
    await Assert.That(rotatingMetrics.KeysRewrapped).IsEqualTo(2L).Because("a subject key and an index key moved");
    await Assert.That(rotatingMetrics.OldestWrapAt).IsEqualTo(clock.GetUtcNow()).Because("every key was wrapped again just now");
  }

  // The store as the registration builds it, with the service's meters, under the first key or the rotated pair.
  private ServiceProvider _provider(TimeProvider clock, bool rotated) {
    var services = new ServiceCollection();
    services.AddSingleton(clock);
    services.AddWhizbangSubjectKeyDatabase(options => {
      options.ConnectionString = _keyConnectionString;
      options.KeyEncryptionKey = rotated ? _second : _first;
      options.KeyEncryptionKeyId = rotated ? "kek-2" : "kek-1";
      if (rotated) {
        options.RetiredKeyEncryptionKeys.Add(new RetiredKeyEncryptionKey { Id = "kek-1", Key = _first });
      }
    });
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task ARetiredKeyEncryptionKey_WithoutItsKey_IsRefused_NamingItAsync() {
    var options = new SubjectKeyDatabaseOptions { ConnectionString = _keyConnectionString, KeyEncryptionKey = _second, KeyEncryptionKeyId = "kek-2" };
    options.RetiredKeyEncryptionKeys.Add(new RetiredKeyEncryptionKey { Id = "kek-1" });

    var refused = await Assert.That(() => new PostgresSubjectKeyStore(options)).Throws<InvalidOperationException>();

    await Assert.That(refused!.Message).Contains("'kek-1'");
  }
}
