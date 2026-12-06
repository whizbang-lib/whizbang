// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;

namespace Whizbang.Core.DataProtection;

/// <summary>Registers a subject key store and everything the pipeline resolves keys through.</summary>
/// <docs>fundamentals/security/subject-data-protection#registration</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/DataProtectionServiceCollectionExtensionsTests.cs</tests>
public static class DataProtectionServiceCollectionExtensions {
  /// <summary>
  /// Registers <paramref name="store"/> as the service's subject key store: the key cache over it, the
  /// <see cref="ISubjectKeyStore"/> applications erase through (a destroy also drops the keys from this instance's cache at
  /// once), the field cipher and the pipeline's <see cref="ProtectedPayloadLeases"/>. A provider package calls this from its
  /// own turnkey registration (for example <c>AddWhizbangSubjectKeyDatabase</c>); applications rarely call it directly.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <param name="store">Creates the provider's store.</param>
  /// <returns>The service collection.</returns>
  public static IServiceCollection AddWhizbangSubjectKeyStore(this IServiceCollection services, Func<IServiceProvider, ISubjectKeyStore> store) =>
    throw new NotImplementedException();
}
