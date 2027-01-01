// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707

using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Messaging;
using Whizbang.Core.Offloads;
using Whizbang.Data.Postgres;
using Whizbang.Offloads.InMemory;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The operator command that re-wraps a store's offloaded-body keys (#2792): a service that holds both the named body
/// store and the named cipher walks the store, moves every format 2 descriptor to the current key without touching a
/// body, and logs what it moved, what it could not, and which retired keys are still referenced. A service that holds
/// either one but not both does nothing. The receptor is registered at runtime by both Postgres drivers.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/OffloadedBodyKeyRewrapReceptor.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Commands/System/RewrapOffloadedBodyKeysCommand.cs</code-under-test>
/// <docs>fundamentals/security/cryptography#rewrap-command</docs>
[Category("Shard1")]
public class OffloadedBodyKeyRewrapReceptorTests {
  private static readonly byte[] _k1 = RandomNumberGenerator.GetBytes(32);
  private static readonly byte[] _k2 = RandomNumberGenerator.GetBytes(32);

  private static AesGcmEnvelopeCipher _cipher(IMessageBodyKeyWrapper wrapper, int format = 2) =>
    new("kv", wrapper, new AesGcmEnvelopeCipherOptions { SealFormatVersion = format });

  private static (ServiceProvider Provider, InMemoryMessageBodyStore Store) _host(bool withCipher = true, bool withStore = true) {
    var services = new ServiceCollection();
    var store = new InMemoryMessageBodyStore("memory");
    if (withStore) {
      services.AddKeyedSingleton<IMessageBodyStore>("memory", (_, _) => store);
    }
    if (withCipher) {
      services.AddWhizbangAesGcmBodyCipher("kv",
        _ => new RotatingAesKeyWrapper(new AesKeyEncryptionKey("kek-2", _k2), [new AesKeyEncryptionKey("kek-1", _k1)]),
        new AesGcmEnvelopeCipherOptions { SealFormatVersion = 2 });
    }
    return (services.BuildServiceProvider(), store);
  }

  private static async Task<MessageBodyClaim> _storeAsync(IMessageBodyStore store, AesGcmEnvelopeCipher cipher) {
    var sealedBody = await cipher.SealAsync("body"u8.ToArray());
    return await store.UploadAsync(sealedBody.Bytes, "application/json", new MessageBodyUploadOptions { Cipher = sealedBody.Descriptor });
  }

  [Test]
  public async Task HandleAsync_RewrapsTheNamedStore_AndLogsWhatItMovedAndTheKeysStillReferencedAsync() {
    var (sp, store) = _host();
    await using var _ = sp;
    var moved = await _storeAsync(store, _cipher(new LocalAesKeyWrapper("kek-1", _k1)));
    await _storeAsync(store, _cipher(new LocalAesKeyWrapper("kek-1", _k1), format: 1));
    var logger = new ListLogger();
    var receptor = new OffloadedBodyKeyRewrapReceptor(sp, logger);

    await receptor.HandleAsync(new RewrapOffloadedBodyKeysCommand("memory", "kv"));

    var download = await ((IMessageBodyStore)store).DownloadWithDescriptorAsync(moved);
    await Assert.That(download.StoredCipher!.KeyId).IsEqualTo("kek-2");
    var report = logger.Entries.Single(e => e.Level == LogLevel.Information).Message;
    await Assert.That(report).Contains("1 re-wrapped");
    await Assert.That(report).Contains("1 format 1");
    await Assert.That(report).Contains("kek-1 (1)")
      .Because("the format 1 body still needs kek-1, so the operator must keep it");
  }

  [Test]
  public async Task HandleAsync_WhenEveryBodyMoved_ReportsThatNoRetiredKeyIsStillReferencedAsync() {
    var (sp, store) = _host();
    await using var _ = sp;
    await _storeAsync(store, _cipher(new LocalAesKeyWrapper("kek-1", _k1)));
    var logger = new ListLogger();

    await new OffloadedBodyKeyRewrapReceptor(sp, logger).HandleAsync(new RewrapOffloadedBodyKeysCommand("memory", "kv"));

    var report = logger.Entries.Single(e => e.Level == LogLevel.Information).Message;
    await Assert.That(report).Contains("1 re-wrapped");
    await Assert.That(report).EndsWith("Retired keys still referenced: none")
      .Because("with every body on the current key, the operator is told kek-1 can be dropped");
  }

  [Test]
  public async Task HandleAsync_ABodyWhoseKeyIsGone_IsLoggedWithItsStorageKeyAndKeyIdAsync() {
    var (sp, store) = _host();
    await using var _ = sp;
    var lost = await _storeAsync(store, _cipher(new LocalAesKeyWrapper("kek-0", RandomNumberGenerator.GetBytes(32))));
    var logger = new ListLogger();

    await new OffloadedBodyKeyRewrapReceptor(sp, logger).HandleAsync(new RewrapOffloadedBodyKeysCommand("memory", "kv"));

    var warning = logger.Entries.Single(e => e.Level == LogLevel.Warning).Message;
    await Assert.That(warning).Contains(lost.StorageKey);
    await Assert.That(warning).Contains("kek-0");
  }

  [Test]
  [Arguments(false, true)]
  [Arguments(true, false)]
  public async Task HandleAsync_AServiceWithoutTheStoreOrTheCipher_DoesNothingAsync(bool withCipher, bool withStore) {
    var (sp, store) = _host(withCipher, withStore);
    await using var _ = sp;
    var claim = await _storeAsync(store, _cipher(new LocalAesKeyWrapper("kek-1", _k1)));
    var logger = new ListLogger();

    await new OffloadedBodyKeyRewrapReceptor(sp, logger).HandleAsync(new RewrapOffloadedBodyKeysCommand("memory", "kv"));

    var download = await ((IMessageBodyStore)store).DownloadWithDescriptorAsync(claim);
    await Assert.That(download.StoredCipher!.KeyId).IsEqualTo("kek-1");
    await Assert.That(logger.Entries.Single().Level).IsEqualTo(LogLevel.Debug);
  }

  [Test]
  public async Task HandleAsync_AStoreThatKeepsNoDescriptors_WarnsThatNothingCouldBeWalkedAsync() {
    var services = new ServiceCollection();
    services.AddKeyedSingleton<IMessageBodyStore>("memory", (_, _) => new BytesOnlyStore());
    services.AddWhizbangAesGcmBodyCipher("kv", "kek-1", _k1);
    await using var sp = services.BuildServiceProvider();
    var logger = new ListLogger();

    await new OffloadedBodyKeyRewrapReceptor(sp, logger).HandleAsync(new RewrapOffloadedBodyKeysCommand("memory", "kv"));

    var warning = logger.Entries.Single().Message;
    await Assert.That(logger.Entries.Single().Level).IsEqualTo(LogLevel.Warning);
    await Assert.That(warning).Contains("memory");
  }

  [Test]
  public async Task HandleAsync_RejectsNoCommand_AndTheConstructorRejectsNullsAsync() {
    await using var sp = new ServiceCollection().BuildServiceProvider();

    await Assert.That(async () => await new OffloadedBodyKeyRewrapReceptor(sp, NullLogger<OffloadedBodyKeyRewrapReceptor>.Instance).HandleAsync(null!))
      .Throws<ArgumentNullException>();
    await Assert.That(() => new OffloadedBodyKeyRewrapReceptor(null!, NullLogger<OffloadedBodyKeyRewrapReceptor>.Instance)).Throws<ArgumentNullException>();
    await Assert.That(() => new OffloadedBodyKeyRewrapReceptor(sp, null!)).Throws<ArgumentNullException>();
  }

  // ---------------------------------------------------------------------------------------------
  // Registration
  // ---------------------------------------------------------------------------------------------

  [Test]
  public async Task Registrar_RegistersTheReceptorAtTheThreeDefaultStages_AndStopsAtOnceAsync() {
    var registry = new CapturingRegistry();
    var services = new ServiceCollection();
    services.AddSingleton<IReceptorRegistry>(registry);
    await using var sp = services.BuildServiceProvider();
    var registrar = new OffloadedBodyKeyRewrapReceptorRegistrar(sp, sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<OffloadedBodyKeyRewrapReceptor>.Instance);

    await registrar.StartAsync(CancellationToken.None);
    var stop = registrar.StopAsync(CancellationToken.None);

    await Assert.That(registry.Stages).IsEquivalentTo([LifecycleStage.LocalImmediateInline, LifecycleStage.PreOutboxInline, LifecycleStage.PostInboxInline]);
    await Assert.That(stop.IsCompleted).IsTrue();
  }

  [Test]
  public async Task Registrar_WithNoRegistry_OrTheNullDefault_StartsWithoutThrowingAsync() {
    await using var bare = new ServiceCollection().BuildServiceProvider();
    var services = new ServiceCollection();
    services.AddSingleton<IReceptorRegistry>(NullReceptorRegistry.Instance);
    await using var nullDefault = services.BuildServiceProvider();

    await new OffloadedBodyKeyRewrapReceptorRegistrar(bare, bare.GetRequiredService<IServiceScopeFactory>(), NullLogger<OffloadedBodyKeyRewrapReceptor>.Instance).StartAsync(CancellationToken.None);
    await new OffloadedBodyKeyRewrapReceptorRegistrar(nullDefault, nullDefault.GetRequiredService<IServiceScopeFactory>(), NullLogger<OffloadedBodyKeyRewrapReceptor>.Instance).StartAsync(CancellationToken.None);
  }

  [Test]
  public async Task BothDrivers_RegisterTheRegistrarOnceAsync() {
    var services = new ServiceCollection();
    services.AddLogging();

    services.AddOffloadedBodyKeyRewrap();
    services.AddOffloadedBodyKeyRewrap();

    await Assert.That(services.Count(d => d.ServiceType == typeof(IHostedService))).IsEqualTo(1);
    await using var sp = services.BuildServiceProvider();
    await Assert.That(sp.GetServices<IHostedService>().Single()).IsTypeOf<OffloadedBodyKeyRewrapReceptorRegistrar>();
  }

  [Test]
  public async Task TheCommand_IsControlPlaneTrafficAsync() {
    await Assert.That(ControlPlaneTypeRegistry.IsControlPlane(TypeNameFormatter.Format(typeof(RewrapOffloadedBodyKeysCommand)))).IsTrue()
      .Because("operator intent with no user behind it: dropped rather than dead-lettered, and no security context required");
  }

  private sealed class ListLogger : ILogger<OffloadedBodyKeyRewrapReceptor> {
    public List<(LogLevel Level, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception)));
  }

  private sealed class CapturingRegistry : IReceptorRegistry {
    public List<LifecycleStage> Stages { get; } = [];
    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) => [];
    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => Stages.Add(stage);
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => Stages.Add(stage);
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }

  private sealed class BytesOnlyStore : IMessageBodyStore {
    public string ProviderName => "memory";
    public Task<MessageBodyClaim> UploadAsync(ReadOnlyMemory<byte> body, string contentType, MessageBodyUploadOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<ReadOnlyMemory<byte>> DownloadAsync(MessageBodyClaim claim, MessageBodyDownloadOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task DeleteAsync(MessageBodyClaim claim, MessageBodyDeleteOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
  }
}
