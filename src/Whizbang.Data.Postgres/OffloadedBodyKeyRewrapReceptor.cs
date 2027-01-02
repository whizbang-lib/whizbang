// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Whizbang.Core;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Messaging;
using Whizbang.Core.Offloads;

namespace Whizbang.Data.Postgres;

/// <summary>
/// Runs <see cref="RewrapOffloadedBodyKeysCommand"/> (#2792): when this service holds both the named body store and the
/// named cipher, it re-wraps the store's offloaded-body keys under the cipher's current key with
/// <see cref="MessageBodyKeyRewrapper"/> and logs the report: what it moved, what it could not and why, and the retired
/// keys still referenced. A service holding only one of them does nothing.
/// </summary>
/// <remarks>
/// A built-in receptor lives in a driver assembly, not in Whizbang.Core, and is registered at runtime by
/// <c>OffloadedBodyKeyRewrapReceptorRegistrar</c> at the three stages a receptor without <c>[FireAt]</c> uses, so the
/// command runs whether it is dispatched locally or received. Both Postgres drivers register it.
/// </remarks>
/// <docs>fundamentals/security/cryptography#rewrap-command</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OffloadedBodyKeyRewrapReceptorTests.cs</tests>
public sealed partial class OffloadedBodyKeyRewrapReceptor : IReceptor<RewrapOffloadedBodyKeysCommand> {
  private readonly IServiceProvider _services;
  private readonly ILogger<OffloadedBodyKeyRewrapReceptor> _logger;

  /// <summary>Creates the receptor over the container that holds the keyed body stores and ciphers.</summary>
  /// <param name="services">The root service provider; body stores and ciphers are keyed singletons.</param>
  /// <param name="logger">Where the report is written.</param>
  public OffloadedBodyKeyRewrapReceptor(IServiceProvider services, ILogger<OffloadedBodyKeyRewrapReceptor> logger) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(logger);
    _services = services;
    _logger = logger;
  }

  /// <inheritdoc />
  public async ValueTask HandleAsync(RewrapOffloadedBodyKeysCommand message, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(message);
    var store = _services.GetKeyedService<IMessageBodyStore>(message.ProviderName);
    var cipher = _services.GetKeyedService<IMessageBodyCipher>(message.CipherName);
    if (store is null || cipher is null) {
      LogNotHeldHere(_logger, message.ProviderName, message.CipherName);
      return;
    }

    var report = await MessageBodyKeyRewrapper.RewrapAsync(store, cipher, cancellationToken).ConfigureAwait(false);
    if (!report.StoreSupported || !report.CipherSupported) {
      LogNothingWalked(_logger, report.ProviderName, report.CipherName, report.StoreSupported, report.CipherSupported);
      return;
    }
    foreach (var failure in report.Failures) {
      LogBodyNotRewrapped(_logger, failure.StorageKey, report.ProviderName, failure.KeyId, failure.Reason);
    }
    var stillReferenced = report.RetiredKeysStillReferenced.Count == 0
      ? "none"
      : string.Join(", ", report.RetiredKeysStillReferenced.Select(static kv => $"{kv.Key} ({kv.Value})"));
    LogReport(_logger, report.ProviderName, report.CipherName, report.Rewrapped, report.AlreadyCurrent,
      report.Format1Skipped, report.Failed, report.Conflicts, report.NoStoredDescriptor, report.OtherCipher, stillReferenced);
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Debug,
    Message = "Offloaded-body key re-wrap of store '{ProviderName}' under cipher '{CipherName}' skipped: this service does not hold both; a service that does runs it")]
  private static partial void LogNotHeldHere(ILogger logger, string providerName, string cipherName);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "Offloaded-body key re-wrap of store '{ProviderName}' under cipher '{CipherName}' walked nothing: the store keeps cipher descriptors beside its bodies = {StoreSupported}, the cipher can re-wrap = {CipherSupported}")]
  private static partial void LogNothingWalked(ILogger logger, string providerName, string cipherName, bool storeSupported, bool cipherSupported);

  [LoggerMessage(EventId = 3, Level = LogLevel.Warning,
    Message = "Offloaded body '{StorageKey}' in store '{ProviderName}' was not re-wrapped; it still needs key '{KeyId}': {Reason}")]
  private static partial void LogBodyNotRewrapped(ILogger logger, string storageKey, string providerName, string keyId, string reason);

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "A source-generated log method: each count is its own structured field, so an operator can query them; a parameter object would log as one opaque value.")]
  [LoggerMessage(EventId = 4, Level = LogLevel.Information,
    Message = "Offloaded-body key re-wrap of store '{ProviderName}' under cipher '{CipherName}': {Rewrapped} re-wrapped, {AlreadyCurrent} already current, {Format1Skipped} format 1 (cannot be re-wrapped), {Failed} failed, {Conflicts} changed by another re-wrap, {NoStoredDescriptor} without a stored descriptor, {OtherCipher} of another cipher. Retired keys still referenced: {StillReferenced}")]
  private static partial void LogReport(ILogger logger, string providerName, string cipherName, int rewrapped, int alreadyCurrent,
    int format1Skipped, int failed, int conflicts, int noStoredDescriptor, int otherCipher, string stillReferenced);
}

/// <summary>
/// Registers <see cref="OffloadedBodyKeyRewrapReceptor"/> with the receptor registry at startup, at the three stages a
/// receptor without <c>[FireAt]</c> uses. In-memory registration only; it touches no database.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S6672:Generic logger injection should match enclosing type", Justification = "The registrar never logs. It receives the logger for the receptor it constructs and hands it straight over, so the category names the type that actually writes the entries.")]
internal sealed class OffloadedBodyKeyRewrapReceptorRegistrar(
    IServiceProvider services,
    IServiceScopeFactory scopeFactory,
    ILogger<OffloadedBodyKeyRewrapReceptor> receptorLogger) : IHostedService {

  public Task StartAsync(CancellationToken cancellationToken) {
    var registry = services.GetService<IReceptorRegistry>();
    // INullDefault, not null: registering into the turnkey null registry throws by design.
    if (registry is null or INullDefault) {
      return Task.CompletedTask;
    }
    _ = scopeFactory;   // the registrar shape every built-in registrar shares; the receptor resolves keyed singletons
    var receptor = new OffloadedBodyKeyRewrapReceptor(services, receptorLogger);
    // #3427: the run walks every body the store holds, so it states its own maximum in place of the default renewal cap
    var longRunning = BuiltInReceptorOptions.Declare(
      BuiltInReceptorOptions.From(services).OffloadedBodyKeyRewrapMaxDuration, nameof(BuiltInReceptorOptions.OffloadedBodyKeyRewrapMaxDuration));
    registry.Register<RewrapOffloadedBodyKeysCommand>(receptor, LifecycleStage.LocalImmediateInline, longRunning);
    registry.Register<RewrapOffloadedBodyKeysCommand>(receptor, LifecycleStage.PreOutboxInline, longRunning);
    registry.Register<RewrapOffloadedBodyKeysCommand>(receptor, LifecycleStage.PostInboxInline, longRunning);
    return Task.CompletedTask;
  }

  public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal static class OffloadedBodyKeyRewrapRegistration {
  /// <summary>
  /// Registers the registrar that runtime-registers <see cref="OffloadedBodyKeyRewrapReceptor"/>. Idempotent.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <returns>The service collection.</returns>
  internal static IServiceCollection AddOffloadedBodyKeyRewrap(this IServiceCollection services) {
    // A factory, not a type: naming the constructor keeps activation free of reflection.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, OffloadedBodyKeyRewrapReceptorRegistrar>(sp =>
      new OffloadedBodyKeyRewrapReceptorRegistrar(
        sp,
        sp.GetRequiredService<IServiceScopeFactory>(),
        sp.GetRequiredService<ILogger<OffloadedBodyKeyRewrapReceptor>>())));
    return services;
  }
}
