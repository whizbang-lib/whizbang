// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;

namespace Whizbang.Core.StorageChanges;

/// <summary>
/// A storage provider's change source, or why it has none (#3241): decided when the container is built, from the provider's
/// configuration and code, so a provider package activates its source from its settings without a registration call. A
/// selection with no source says why, and the start refusal of a watch with no source quotes it.
/// </summary>
/// <param name="Source">The source, or <see langword="null"/> for none.</param>
/// <param name="Reason">Why it is active or not, for example <c>Whizbang:Storage:AzureBlob:Changes:Source is not set</c>.</param>
/// <docs>fundamentals/storage/storage-change-events#writing-a-source</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeRegistrationTests.cs</tests>
public sealed record StorageChangeSourceSelection(IStorageChangeSource? Source, string Reason) {
  /// <summary>
  /// Every storage change source of <paramref name="services"/>: those registered as <see cref="IStorageChangeSource"/>,
  /// then those a provider selected.
  /// </summary>
  /// <param name="services">The service provider.</param>
  /// <returns>The sources.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeRegistrationTests.cs:AProvidersSelection_AddsItsSource_OrSaysWhyItHasNoneAsync</tests>
  public static IReadOnlyList<IStorageChangeSource> Resolve(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return [.. services.GetServices<IStorageChangeSource>(),
      .. services.GetServices<StorageChangeSourceSelection>().Select(static s => s.Source).OfType<IStorageChangeSource>()];
  }

  /// <summary>Why each provider that selected no source has none.</summary>
  /// <param name="services">The service provider.</param>
  /// <returns>The reasons.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeRegistrationTests.cs:AProvidersSelection_AddsItsSource_OrSaysWhyItHasNoneAsync</tests>
  public static IReadOnlyList<string> ResolveInactive(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return [.. services.GetServices<StorageChangeSourceSelection>().Where(static s => s.Source is null).Select(static s => s.Reason)];
  }
}
