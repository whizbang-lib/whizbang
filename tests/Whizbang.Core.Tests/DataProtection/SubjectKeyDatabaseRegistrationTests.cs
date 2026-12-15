// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Offloads;
using Whizbang.Core.Startup;
using Whizbang.Data.Postgres.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// Tests for the turnkey registration of the separate-database key store: configuration binding, code overrides, and the
/// refusals that keep it from starting without a database or a key encryption key. No connection is opened.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/SubjectKeyDatabaseServiceCollectionExtensions.cs</code-under-test>
public class SubjectKeyDatabaseRegistrationTests {
  private static readonly string _kek = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

  private static ServiceProvider _provider(Dictionary<string, string?> settings, Action<SubjectKeyDatabaseOptions>? configure = null) {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    services.AddWhizbangSubjectKeyDatabase(configure);
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task Configuration_SetsTheConnectionSchemaAndKey_UnderItsSectionAsync() {
    await using var provider = _provider(new() {
      ["Whizbang:DataProtection:KeyDatabase:ConnectionString"] = "Host=keys.invalid;Database=keys",
      ["Whizbang:DataProtection:KeyDatabase:Schema"] = "vault",
      ["Whizbang:DataProtection:KeyDatabase:KeyEncryptionKey"] = _kek,
      ["Whizbang:DataProtection:KeyDatabase:KeyEncryptionKeyId"] = "kek-7",
    });

    var options = provider.GetRequiredService<SubjectKeyDatabaseOptions>();

    await Assert.That(SubjectKeyDatabaseOptions.SECTION).IsEqualTo("Whizbang:DataProtection:KeyDatabase");
    await Assert.That(options.ConnectionString!.Reveal()).IsEqualTo("Host=keys.invalid;Database=keys");
    await Assert.That(options.Schema).IsEqualTo("vault");
    await Assert.That(options.KeyEncryptionKeyId).IsEqualTo("kek-7");
    await Assert.That(provider.GetRequiredService<PostgresSubjectKeyStore>().Schema).IsEqualTo("vault");
    await Assert.That(provider.GetRequiredService<ISubjectKeyStore>()).IsNotNull();
    await Assert.That(provider.GetRequiredService<ISubjectKeyCache>()).IsNotNull();
    await Assert.That(provider.GetServices<IStartupStep>().OfType<SubjectKeyDatabaseStartupStep>().Count()).IsEqualTo(1);
  }

  [Test]
  public async Task Code_WinsOverConfiguration_AndAWrapperNeedsNoKeyAsync() {
    var wrapper = new LocalAesKeyWrapper("vault-key", RandomNumberGenerator.GetBytes(32));
    await using var provider = _provider(new() {
      ["Whizbang:DataProtection:KeyDatabase:ConnectionString"] = "Host=config.invalid;Database=keys",
    }, options => {
      options.ConnectionString = "Host=code.invalid;Database=keys";
      options.KeyWrapper = wrapper;
    });

    var options = provider.GetRequiredService<SubjectKeyDatabaseOptions>();

    await Assert.That(options.ConnectionString!.Reveal()).IsEqualTo("Host=code.invalid;Database=keys");
    await Assert.That(options.Schema).IsEqualTo("public");
    await Assert.That(provider.GetRequiredService<PostgresSubjectKeyStore>()).IsNotNull();
  }

  [Test]
  public async Task NoConnectionString_OrNoKeyEncryptionKey_RefusesToBuildTheStoreAsync() {
    await using var noDatabase = _provider(new() { ["Whizbang:DataProtection:KeyDatabase:KeyEncryptionKey"] = _kek });
    await using var noKey = _provider(new() { ["Whizbang:DataProtection:KeyDatabase:ConnectionString"] = "Host=keys.invalid" });
    await using var shortKey = _provider(new() {
      ["Whizbang:DataProtection:KeyDatabase:ConnectionString"] = "Host=keys.invalid",
      ["Whizbang:DataProtection:KeyDatabase:KeyEncryptionKey"] = Convert.ToBase64String(new byte[8]),
    });

    await Assert.That(() => noDatabase.GetRequiredService<PostgresSubjectKeyStore>()).Throws<InvalidOperationException>()
      .WithMessageContaining("ConnectionString");
    await Assert.That(() => noKey.GetRequiredService<PostgresSubjectKeyStore>()).Throws<InvalidOperationException>()
      .WithMessageContaining("KeyEncryptionKey");
    await Assert.That(() => shortKey.GetRequiredService<PostgresSubjectKeyStore>()).Throws<ArgumentException>();
  }

  [Test]
  public async Task WithoutConfiguration_CodeAloneConfiguresIt_AndNullArgumentsAreRefusedAsync() {
    var services = new ServiceCollection();
    services.AddWhizbangSubjectKeyDatabase(options => {
      options.ConnectionString = "Host=code.invalid";
      options.KeyEncryptionKey = _kek;
    });
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<PostgresSubjectKeyStore>()).IsNotNull();
    await Assert.That(() => ((IServiceCollection)null!).AddWhizbangSubjectKeyDatabase()).Throws<ArgumentNullException>();
    await Assert.That(() => new PostgresSubjectKeyStore(null!)).Throws<ArgumentNullException>();
  }

  /// <summary>
  /// #3089: a rotated key encryption key keeps its predecessor configured as retired, bound from configuration like the
  /// current one, so every key wrapped under it still reads until the re-wrap has moved it.
  /// </summary>
  [Test]
  public async Task RetiredKeyEncryptionKeys_BindFromConfiguration_BesideTheCurrentOneAsync() {
    var retired = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    await using var provider = _provider(new() {
      ["Whizbang:DataProtection:KeyDatabase:ConnectionString"] = "Host=keys.invalid;Database=keys",
      ["Whizbang:DataProtection:KeyDatabase:KeyEncryptionKey"] = _kek,
      ["Whizbang:DataProtection:KeyDatabase:KeyEncryptionKeyId"] = "kek-2",
      ["Whizbang:DataProtection:KeyDatabase:RetiredKeyEncryptionKeys:0:Id"] = "kek-1",
      ["Whizbang:DataProtection:KeyDatabase:RetiredKeyEncryptionKeys:0:Key"] = retired,
      ["Whizbang:DataProtection:KeyDatabase:RetiredKeyEncryptionKeys:1:Key"] = retired,
    });

    var options = provider.GetRequiredService<SubjectKeyDatabaseOptions>();

    await Assert.That(options.RetiredKeyEncryptionKeys.Count).IsEqualTo(2);
    await Assert.That(options.RetiredKeyEncryptionKeys[0].Id).IsEqualTo("kek-1");
    await Assert.That(options.RetiredKeyEncryptionKeys[0].Key!.Reveal()).IsEqualTo(retired);
    await Assert.That(options.RetiredKeyEncryptionKeys[1].Id).IsEqualTo(string.Empty).Because("a retired key named by no id binds as such, and is refused");
    await Assert.That(() => provider.GetRequiredService<PostgresSubjectKeyStore>()).Throws<ArgumentException>();
  }

  [Test]
  public async Task TheRetiredKeyRefusal_NamesTheKeyAndTheCount_AndCarriesItsCauseAsync() {
    var cause = new InvalidOperationException("cause");
    var refusal = new SubjectKeyEncryptionKeyRetiredException("kek-1", 3, cause);

    await Assert.That(refusal.KeyEncryptionKeyId).IsEqualTo("kek-1");
    await Assert.That(refusal.Keys).IsEqualTo(3L);
    await Assert.That(refusal.Message).Contains("3 key(s)");
    await Assert.That(refusal.InnerException).IsSameReferenceAs(cause);
    await Assert.That(new SubjectKeyEncryptionKeyRetiredException().Message).IsNotNull();
    await Assert.That(new SubjectKeyEncryptionKeyRetiredException("named").Message).IsEqualTo("named");
    await Assert.That(new SubjectKeyEncryptionKeyRetiredException("named", cause).InnerException).IsSameReferenceAs(cause);
  }

  [Test]
  public async Task TheRefusal_CarriesItsMessageAndCauseAsync() {
    var cause = new InvalidOperationException("cause");

    await Assert.That(new SubjectKeyDatabaseRefusedException().Message).IsNotNull();
    await Assert.That(new SubjectKeyDatabaseRefusedException("same", cause).InnerException).IsSameReferenceAs(cause);
  }

  /// <summary>
  /// #3018: the key database tells the erasure follower to wait for its tables, so the follower's first poll does not ask
  /// a store whose startup step has not run yet.
  /// </summary>
  [Test]
  public async Task TheRegistration_MakesTheFollowersFirstPollWaitForTheStoresTablesAsync() {
    var services = new ServiceCollection();
    services.AddWhizbangSubjectKeyDatabase(options => {
      options.ConnectionString = "Host=keys.invalid;Database=keys";
      options.KeyEncryptionKey = Convert.ToBase64String(new byte[32]);
    });
    await using var provider = services.BuildServiceProvider();

    var follower = provider.GetRequiredService<SubjectErasureFollower>();
    using var stop = new CancellationTokenSource();
    var waiting = follower.BeforeFirstPoll!(stop.Token);
    var waitingBeforeTheTablesExist = waiting.IsCompleted;
    await stop.CancelAsync();

    await Assert.That(provider.GetServices<SubjectErasureFollowerPrerequisite>().Count()).IsEqualTo(1);
    await Assert.That(waitingBeforeTheTablesExist).IsFalse().Because("the tables are created by the startup step, which has not run");
    await Assert.That(async () => await waiting).Throws<OperationCanceledException>();
  }

  [Test]
  public async Task AProviderWithNothingToPrepare_LeavesTheFollowersFirstPollUnheldAsync() {
    var services = new ServiceCollection();
    services.AddWhizbangSubjectKeyStore(_ => new FakeSubjectKeyStore());
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<SubjectErasureFollower>().BeforeFirstPoll).IsNull();
  }
}

