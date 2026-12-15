// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Startup;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>Registers the separate-database subject key store.</summary>
/// <docs>fundamentals/security/subject-data-protection#registration</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyDatabaseRegistrationTests.cs</tests>
public static class SubjectKeyDatabaseServiceCollectionExtensions {
  /// <summary>
  /// Keeps subject keys in a dedicated PostgreSQL database: binds <see cref="SubjectKeyDatabaseOptions"/> from
  /// <c>Whizbang:DataProtection:KeyDatabase</c>, then applies <paramref name="configure"/>; registers the store through
  /// <see cref="Whizbang.Core.DataProtection.DataProtectionServiceCollectionExtensions.AddWhizbangSubjectKeyStore"/>, and the
  /// <c>SubjectKeyDatabase</c> startup step that creates <c>wh_subjects</c> and refuses the service's own database.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <param name="configure">Sets options in code; wins over configuration.</param>
  /// <returns>The service collection.</returns>
  public static IServiceCollection AddWhizbangSubjectKeyDatabase(this IServiceCollection services, Action<SubjectKeyDatabaseOptions>? configure = null) {
    ArgumentNullException.ThrowIfNull(services);
    services.TryAddSingleton(sp => {
      var options = new SubjectKeyDatabaseOptions();
      if (sp.GetService<IConfiguration>()?.GetSection(SubjectKeyDatabaseOptions.SECTION) is { } section) {
        options.ConnectionString = section["ConnectionString"] ?? options.ConnectionString;
        options.Schema = section["Schema"] ?? options.Schema;
        options.KeyEncryptionKey = section["KeyEncryptionKey"] ?? options.KeyEncryptionKey;
        options.KeyEncryptionKeyId = section["KeyEncryptionKeyId"] ?? options.KeyEncryptionKeyId;
        // #3065: pseudonymized subject ids, and the pepper (a secret: never logged, never in the key database).
        options.PseudonymizeSubjects = bool.TryParse(section["PseudonymizeSubjects"], out var pseudonymize) && pseudonymize;
        options.SubjectPepper = section["SubjectPepper"] ?? options.SubjectPepper;
        options.SubjectPepperId = section["SubjectPepperId"] ?? options.SubjectPepperId;
        // #3089: key encryption keys a rotation retired, read until the re-wrap has moved every key off them.
        foreach (var retired in section.GetSection("RetiredKeyEncryptionKeys").GetChildren()) {
          options.RetiredKeyEncryptionKeys.Add(new RetiredKeyEncryptionKey { Id = retired["Id"] ?? string.Empty, Key = retired["Key"] });
        }
        foreach (var retired in section.GetSection("RetiredSubjectPeppers").GetChildren()) {
          options.RetiredSubjectPeppers.Add(new RetiredSubjectPepper { Id = retired["Id"] ?? string.Empty, Pepper = retired["Pepper"] });
        }
      }
      configure?.Invoke(options);
      return options;
    });
    services.TryAddSingleton(sp => Metered(
      new PostgresSubjectKeyStore(sp.GetRequiredService<SubjectKeyDatabaseOptions>(), sp.GetService<TimeProvider>()), sp));
    // #3018: the follower's first poll waits until the startup step below has created the feed's tables.
    services.AddSingleton(sp =>
      new SubjectErasureFollowerPrerequisite(sp.GetRequiredService<PostgresSubjectKeyStore>().WhenSchemaEnsuredAsync));
    services.AddWhizbangSubjectKeyStore(sp => sp.GetRequiredService<PostgresSubjectKeyStore>());
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupStep, SubjectKeyDatabaseStartupStep>(sp =>
      new SubjectKeyDatabaseStartupStep(sp.GetRequiredService<PostgresSubjectKeyStore>(), sp.GetService<PostgresArchiveConnection>())));
    return services;
  }

  /// <summary>
  /// Wires <paramref name="store"/> to the service's data protection meters (#3089): the keys each re-wrap batch moves and
  /// the age of the oldest wrap in use.
  /// </summary>
  internal static PostgresSubjectKeyStore Metered(PostgresSubjectKeyStore store, IServiceProvider services) {
    var metrics = services.GetRequiredService<SubjectDataProtectionMetrics>();
    store.KeysRewrapped = metrics.CountRewrapped;
    store.OldestWrapObserved = metrics.RecordOldestWrap;
    return store;
  }
}
