// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;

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
  public static IServiceCollection AddWhizbangSubjectKeyDatabase(this IServiceCollection services, Action<SubjectKeyDatabaseOptions>? configure = null) =>
    throw new NotImplementedException();
}
