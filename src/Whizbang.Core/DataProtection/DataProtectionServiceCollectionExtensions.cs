// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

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
  public static IServiceCollection AddWhizbangSubjectKeyStore(this IServiceCollection services, Func<IServiceProvider, ISubjectKeyStore> store) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(store);
    services.AddSingleton(sp => new SubjectKeyStoreBacking(store(sp)));
    services.TryAddSingleton(sp => Options.Create(_cacheOptions(sp.GetService<IConfiguration>())));
    services.AddSingleton<ISubjectKeyCache>(sp => new SubjectKeyCache(
      sp.GetRequiredService<SubjectKeyStoreBacking>().Store,
      sp.GetRequiredService<IOptions<SubjectKeyCacheOptions>>(),
      sp.GetService<TimeProvider>() ?? TimeProvider.System));
    services.AddSingleton<ISubjectKeyStore>(sp => new LocallyRevokingSubjectKeyStore(
      sp.GetRequiredService<SubjectKeyStoreBacking>().Store, sp.GetRequiredService<ISubjectKeyCache>()));
    AddProtectedPayloadDefaults(services);
    // The defaults may already hold leases built with no key store; these are the service's leases now.
    services.Replace(ServiceDescriptor.Singleton(sp => new ProtectedPayloadLeases(
      sp.GetRequiredService<ISubjectKeyCache>(), sp.GetRequiredService<IFieldCipher>()) {
      DefaultProjectionStorage = sp.GetRequiredService<IOptions<DataProtectionOptions>>().Value.DefaultProjectionStorage,
      KeyFetchTimeout = sp.GetRequiredService<IOptions<DataProtectionOptions>>().Value.KeyFetchTimeout,
      IndexKeyStore = sp.GetRequiredService<SubjectKeyStoreBacking>().Store,
    }));
    _addErasure(services);
    return services;
  }

  // #2980: the erase API, and the follower of the key store's erasure feed every instance runs. With a storage driver's
  // ledger, locator and rows registered, the follower also cascades each erasure in this service's database.
  private static void _addErasure(IServiceCollection services) {
    services.TryAddSingleton(sp => Options.Create(SubjectErasureFollowerOptions.Read(sp.GetService<IConfiguration>())));
    services.TryAddSingleton<ISubjectEraser>(sp => new SubjectEraser(
      sp.GetRequiredService<ISubjectKeyStore>(), sp.GetService<ISubjectStreamLocator>(), sp.GetService<Signals.ISignalBus>()));
    services.TryAddSingleton<ISubjectErasureCascade>(sp => new SubjectErasureCascade(
      sp.GetRequiredService<ISubjectStreamLocator>(), sp.GetRequiredService<ISubjectErasureRows>(),
      sp.GetRequiredService<IServiceScopeFactory>(),
      sp.GetRequiredService<IOptions<DataProtectionOptions>>().Value.DefaultProjectionStorage,
      sp.GetService<Microsoft.Extensions.Logging.ILogger<SubjectErasureCascade>>()));
    services.TryAddSingleton(sp => new SubjectErasureFollower(
      sp.GetRequiredService<ISubjectKeyStore>(), sp.GetRequiredService<ISubjectKeyCache>(),
      sp.GetRequiredService<IOptions<SubjectErasureFollowerOptions>>(),
      sp.GetService<ISubjectErasureLedger>(),
      sp.GetService<ISubjectErasureRows>() is null || sp.GetService<ISubjectStreamLocator>() is null
        ? null
        : sp.GetRequiredService<ISubjectErasureCascade>(),
      sp.GetService<Signals.ISignalBus>(), sp.GetService<TimeProvider>(),
      sp.GetService<Microsoft.Extensions.Logging.ILogger<SubjectErasureFollower>>()));
    // A stalled cascade, or a feed it cannot read, shows in the service's health as degraded.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Health.IWhizbangHealthSource, SubjectErasureHealthSource>(
      static sp => new SubjectErasureHealthSource(sp.GetRequiredService<SubjectErasureFollower>())));
    // Coordinate: a service that was down catches up on the erasures it missed before it accepts commands.
    Startup.WhizbangWorkerServiceCollectionExtensions.AddWhizbangWorker(services, Startup.StartupStage.Coordinate, static sp => sp.GetRequiredService<SubjectErasureFollower>());
  }

  /// <summary>
  /// The defaults every service gets (from <c>AddWhizbang</c>): the built-in field cipher, leases over whatever key cache is
  /// registered (none: a protected payload fails), and the startup step that fails start when a protected type this service
  /// reads, consumes or writes has no key store (#2900). TryAdd throughout, so a host's own registration wins.
  /// </summary>
  internal static void AddProtectedPayloadDefaults(IServiceCollection services) {
    services.TryAddSingleton<IFieldCipher, AesGcmFieldCipher>();
    services.TryAddSingleton(sp => Options.Create(DataProtectionOptions.Read(sp.GetService<IConfiguration>())));
    services.TryAddSingleton(sp => new ProtectedPayloadLeases(sp.GetService<ISubjectKeyCache>(), sp.GetRequiredService<IFieldCipher>()) {
      DefaultProjectionStorage = sp.GetRequiredService<IOptions<DataProtectionOptions>>().Value.DefaultProjectionStorage,
      KeyFetchTimeout = sp.GetRequiredService<IOptions<DataProtectionOptions>>().Value.KeyFetchTimeout,
    });
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Startup.IStartupStep, SubjectKeyStoreStartupStep>(
      sp => new SubjectKeyStoreStartupStep(
        sp.GetService<ISubjectKeyStore>(), sp.GetService<Messaging.IEventTypeProvider>() ?? Messaging.NullEventTypeProvider.Instance,
        sp.GetService<Messaging.IConsumerRegistry>(), sp.GetService<Messaging.IAuthorRegistry>()) {
        Leases = sp.GetRequiredService<ProtectedPayloadLeases>(),
      }));
  }

  // Whizbang:DataProtection:KeyCache:Ttl, read as a time span; the default when absent.
  private static SubjectKeyCacheOptions _cacheOptions(IConfiguration? configuration) {
    var options = new SubjectKeyCacheOptions();
    if (configuration?[$"{SubjectKeyCacheOptions.SECTION}:Ttl"] is { } ttl) {
      options.Ttl = TimeSpan.Parse(ttl, System.Globalization.CultureInfo.InvariantCulture);
    }
    return options;
  }

  /// <summary>The provider's own store, which the cache reads through; applications see the revoking one.</summary>
  private sealed record SubjectKeyStoreBacking(ISubjectKeyStore Store);
}

/// <summary>
/// The <see cref="ISubjectKeyStore"/> a service resolves: the provider's store, with a destroy also revoking the destroyed
/// keys from this instance's cache at once. Other instances drop them when their idle expiry passes.
/// </summary>
internal sealed class LocallyRevokingSubjectKeyStore(ISubjectKeyStore inner, ISubjectKeyCache cache) : ISubjectKeyStore {
  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetOrCreateManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
    inner.GetOrCreateManyAsync(refs, cancellationToken);

  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
    inner.GetManyAsync(refs, cancellationToken);

  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
    inner.GetManyAsync(selector, cancellationToken);

  public ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
    inner.DescribeAsync(selector, cancellationToken);

  public ValueTask<long> GetErasureSequenceAsync(CancellationToken cancellationToken = default) =>
    inner.GetErasureSequenceAsync(cancellationToken);

  public ValueTask<IReadOnlyList<SubjectErasure>> ReadErasuresAsync(long afterSequence, int max, CancellationToken cancellationToken = default) =>
    inner.ReadErasuresAsync(afterSequence, max, cancellationToken);

  public ValueTask<IReadOnlyDictionary<ProtectedIndexSlice, SubjectKey>> GetOrCreateIndexKeysAsync(
      IReadOnlyCollection<ProtectedIndexSlice> slices, CancellationToken cancellationToken = default) =>
    inner.GetOrCreateIndexKeysAsync(slices, cancellationToken);

  public async ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) {
    var removed = await inner.DestroyManyAsync(selector, dryRun, cancellationToken).ConfigureAwait(false);
    if (!dryRun) {
      cache.Revoke(removed);
    }
    return removed;
  }
}
