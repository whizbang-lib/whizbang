// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Whizbang.Central.Client;
using Whizbang.Central.Tests;
using Whizbang.Core.DataProtection;

namespace Whizbang.Central.Component.Tests;

/// <summary>Subject keys in memory: what the key database answers, for endpoint tests that need no database.</summary>
internal sealed class InMemorySubjectKeyStore : ISubjectKeyStore {
  private readonly Dictionary<SubjectKeyRef, SubjectKey> _keys = [];
  private readonly Dictionary<ProtectedIndexSlice, SubjectKey> _index = [];
  private readonly List<SubjectErasure> _erasures = [];

  /// <summary>Who asked for each erasure, by sequence: what the key database records beside the feed entry.</summary>
  internal Dictionary<long, string?> RequestedBy { get; } = [];

  internal int Calls { get; private set; }

  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetOrCreateManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) {
    Calls++;
    foreach (var reference in refs.Where(r => !_keys.ContainsKey(r))) {
      _keys[reference] = SubjectKey.CreateRandom();
    }
    return ValueTask.FromResult<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>>(refs.Distinct().ToDictionary(r => r, r => _keys[r]));
  }

  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) {
    Calls++;
    return ValueTask.FromResult<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>>(
      refs.Distinct().Where(_keys.ContainsKey).ToDictionary(r => r, r => _keys[r]));
  }

  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) {
    Calls++;
    return ValueTask.FromResult<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>>(
      _keys.Where(k => selector.Matches(k.Key)).ToDictionary(k => k.Key, k => k.Value));
  }

  public ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) {
    Calls++;
    return ValueTask.FromResult<IReadOnlyList<SubjectKeyRef>>([.. _keys.Keys.Where(selector.Matches)]);
  }

  public ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) =>
    dryRun ? DescribeAsync(selector, cancellationToken) : Destroy(selector, requestedBy: null);

  /// <summary>Destroys the matching keys and, when it removed any, appends the erasure, naming who asked.</summary>
  internal ValueTask<IReadOnlyList<SubjectKeyRef>> Destroy(SubjectKeySelector selector, string? requestedBy) {
    Calls++;
    selector.ThrowIfOpen();
    List<SubjectKeyRef> matched = [.. _keys.Keys.Where(selector.Matches)];
    foreach (var reference in matched) {
      _keys.Remove(reference);
    }
    if (matched.Count > 0) {
      var erasure = new SubjectErasure(_erasures.Count + 1, selector, matched, DateTimeOffset.UnixEpoch);
      _erasures.Add(erasure);
      RequestedBy[erasure.Sequence] = requestedBy;
    }
    return ValueTask.FromResult<IReadOnlyList<SubjectKeyRef>>(matched);
  }

  public ValueTask<long> GetErasureSequenceAsync(CancellationToken cancellationToken = default) =>
    ValueTask.FromResult((long)_erasures.Count);

  public ValueTask<IReadOnlyList<SubjectErasure>> ReadErasuresAsync(long afterSequence, int max, CancellationToken cancellationToken = default) =>
    ValueTask.FromResult<IReadOnlyList<SubjectErasure>>([.. _erasures.Where(e => e.Sequence > afterSequence).Take(max)]);

  public ValueTask<IReadOnlyDictionary<ProtectedIndexSlice, SubjectKey>> GetOrCreateIndexKeysAsync(IReadOnlyCollection<ProtectedIndexSlice> slices, CancellationToken cancellationToken = default) {
    Calls++;
    foreach (var slice in slices.Where(s => !_index.ContainsKey(s))) {
      _index[slice] = SubjectKey.CreateRandom();
    }
    return ValueTask.FromResult<IReadOnlyDictionary<ProtectedIndexSlice, SubjectKey>>(slices.Distinct().ToDictionary(s => s, s => _index[s]));
  }
}

/// <summary>The audited destroy over the in-memory store: the erasure names its audit record, as the key database's does.</summary>
internal sealed class InMemoryKeyDestroyer(InMemorySubjectKeyStore store) : ICentralKeyDestroyer {
  public ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyAsync(SubjectKeySelector selector, long auditId, CancellationToken cancellationToken) =>
    store.Destroy(selector, PostgresCentralKeyDestroyer.RequestedBy(auditId));
}

/// <summary>
/// A central service on a test server over an in-memory directory and key store, and services that call it with the real
/// client, each with its own enrolled key pair.
/// </summary>
internal sealed class CentralHost : IAsyncDisposable {
  private readonly List<ServiceProvider> _clients = [];

  private CentralHost(WebApplication app, InMemoryCentralDirectory directory, InMemorySubjectKeyStore store) {
    App = app;
    Registry = directory;
    Store = store;
  }

  internal WebApplication App { get; }
  internal InMemoryCentralDirectory Registry { get; }
  internal InMemorySubjectKeyStore Store { get; }
  internal TestServer Server => App.GetTestServer();
  internal HttpClient Http => Server.CreateClient();

  internal static async Task<CentralHost> StartAsync(Action<IServiceCollection>? services = null, Action<WebApplication>? map = null,
      Dictionary<string, string?>? settings = null) {
    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseTestServer();
    builder.Configuration.AddInMemoryCollection(settings ?? []);
    var directory = new InMemoryCentralDirectory();
    var store = new InMemorySubjectKeyStore();
    builder.Services.AddSingleton<ICentralDirectory>(directory);
    builder.Services.AddSingleton<ICentralKeyDestroyer>(new InMemoryKeyDestroyer(store));
    builder.Services.AddWhizbangCentral(keyDatabase: static o => {
      o.ConnectionString = "Host=central-test-unused";
      o.KeyEncryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    });
    builder.Services.AddWhizbangSubjectKeyStore(_ => store);
    services?.Invoke(builder.Services);
    var app = builder.Build();
    app.MapWhizbangCentral();
    app.MapWhizbangCentralEnrollment();
    map?.Invoke(app);
    await app.StartAsync();
    return new CentralHost(app, directory, store);
  }

  /// <summary>A service enrolled with <paramref name="grants"/>, calling the central service with the real client.</summary>
  internal async Task<(ServiceProvider Services, CentralCredential Credential)> EnrollServiceAsync(string service,
      IReadOnlyCollection<string>? grants = null, Action<IServiceCollection>? more = null, Dictionary<string, string?>? settings = null) {
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var credential = await Registry.EnrollAsync(service, key.ExportSubjectPublicKeyInfoPem(), grants);
    var services = new ServiceCollection();
    var values = new Dictionary<string, string?> {
      ["Whizbang:Central:Client:Address"] = "http://localhost/",
      ["Whizbang:Central:Client:Service"] = service,
      ["Whizbang:Central:Client:CredentialId"] = credential.CredentialId.ToString(),
      ["Whizbang:Central:Client:PrivateKey"] = key.ExportPkcs8PrivateKeyPem(),
    };
    foreach (var (name, value) in settings ?? []) {
      values[name] = value;
    }
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    more?.Invoke(services);
    services.AddWhizbangCentralClient();
    services.AddHttpClient(CentralRoutes.HTTP_CLIENT).ConfigurePrimaryHttpMessageHandler(() => Server.CreateHandler());
    var provider = services.BuildServiceProvider();
    _clients.Add(provider);
    return (provider, credential);
  }

  public async ValueTask DisposeAsync() {
    foreach (var client in _clients) {
      await client.DisposeAsync();
    }
    await App.StopAsync();
    await App.DisposeAsync();
  }
}
