// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable S1144, RCS1213, S2325, CS9113, RCS1163, S4487, CS0067, S3264, CA1822, S2933, CS0169, RCS1170, CA1823, IDE0052 // RED: stubs until the GREEN commit

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Whizbang.Core.StorageChanges;

/// <summary>
/// Registers storage change events (#3241). <c>AddWhizbang()</c> calls it, so every service reads its watches from
/// <c>Whizbang:StorageChanges</c> and refuses to start when a watch asks for what its source cannot report; a storage
/// provider package registers the sources, and a Postgres driver keeps the reader's positions and dispatched ids in the
/// service's database.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#configuration</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeRegistrationTests.cs</tests>
public static class StorageChangeServiceCollectionExtensions {
  /// <summary>
  /// Registers the watches (bound from <c>Whizbang:StorageChanges</c> and checked against the sources when the host
  /// starts), the in-process ledger unless a driver registered one, the dispatcher publisher and the worker, started at
  /// <see cref="Startup.StartupStage.Running"/>. Safe to call more than once.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <returns>The same collection.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeRegistrationTests.cs:AddWhizbang_RegistersStorageChanges_WithNothingWatchedAsync</tests>
  public static IServiceCollection AddWhizbangStorageChanges(this IServiceCollection services) => throw new NotImplementedException();

  /// <summary>
  /// Registers storage change events, then <paramref name="configure"/>, which runs after configuration is bound and so
  /// wins over it: for watches declared in code.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <param name="configure">Adds watches or changes settings.</param>
  /// <returns>The same collection.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeRegistrationTests.cs:AWatchDeclaredInCode_IsCheckedAndReadLikeAConfiguredOneAsync</tests>
  public static IServiceCollection AddWhizbangStorageChanges(this IServiceCollection services, Action<StorageChangeOptions> configure) =>
    throw new NotImplementedException();
}
