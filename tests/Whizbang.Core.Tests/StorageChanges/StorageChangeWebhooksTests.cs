// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Core.Tests.StorageChanges;

/// <summary>
/// #3241: a source its provider calls is given each web request, with the one save every trigger uses; a service whose
/// source is read answers 404, and two such sources are refused, since there is one endpoint.
/// </summary>
/// <code-under-test>src/Whizbang.Core/StorageChanges/StorageChangeWebhooks.cs</code-under-test>
/// <docs>fundamentals/storage/storage-change-events#a-source-the-provider-calls</docs>
public class StorageChangeWebhooksTests {
  private static readonly StorageChangeWebhookRequest _request = new("POST", static _ => null, Stream.Null);

  private static ServiceProvider _provider(RecordingStorageChangePublisher publisher, params IStorageChangeSource[] sources) {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IStorageChangePublisher>(publisher);
    services.AddWhizbangStorageChanges(options => options.Watches["w"] = new StorageChangeWatch {
      Kinds = StorageChangeCapabilities.ObjectDeleted,
      Source = sources.FirstOrDefault(static s => s is IStorageChangeWebhookSource)?.Name,
    });
    foreach (var source in sources) {
      services.AddSingleton(source);
    }
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task ARequest_IsGivenToTheSourceItsProviderCalls_AndSavedOnceAsync() {
    var publisher = new RecordingStorageChangePublisher();
    var called = new FakeWebhookSource("called");
    await using var provider = _provider(publisher, new FakeStorageChangeSource(StorageChangeCapabilities.ObjectDeleted, name: "read"), called);
    var webhooks = provider.GetRequiredService<StorageChangeWebhooks>();

    var first = await webhooks.HandleAsync(_request, default);
    var again = await webhooks.HandleAsync(_request, default);

    await Assert.That(first.StatusCode).IsEqualTo(299).Because("the source chooses the status");
    await Assert.That(again.StatusCode).IsEqualTo(299);
    await Assert.That(called.Passes.Select(static p => (p.Dispatched, p.Duplicates))).IsEquivalentTo([(1, 0), (0, 1)],
      TUnit.Assertions.Enums.CollectionOrdering.Matching).Because("a delivery that comes again is found dispatched");
    await Assert.That(publisher.Published.Single().Source).IsEqualTo("called");
  }

  [Test]
  public async Task AServiceWhoseSourceIsRead_Answers404Async() {
    await using var provider = _provider(new RecordingStorageChangePublisher(), new FakeStorageChangeSource(StorageChangeCapabilities.ObjectDeleted));

    var answer = await provider.GetRequiredService<StorageChangeWebhooks>().HandleAsync(_request, default);

    await Assert.That(answer.StatusCode).IsEqualTo(404);
    await Assert.That(answer.Headers).IsEmpty();
    await Assert.That(answer.Json).IsNull();
  }

  [Test]
  public async Task TwoSourcesTheirProvidersCall_AreRefused_NamingBothAsync() {
    await using var provider = _provider(new RecordingStorageChangePublisher(), new FakeWebhookSource("one"), new FakeWebhookSource("two"));
    var webhooks = provider.GetRequiredService<StorageChangeWebhooks>();

    await Assert.That(async () => await webhooks.HandleAsync(_request, default)).Throws<InvalidOperationException>().WithMessageMatching("*(one, two)*one endpoint*");
    await Assert.That(async () => await webhooks.HandleAsync(null!, default)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task AnEndpoint_SaysItIsMappedAsync() {
    await using var provider = _provider(new RecordingStorageChangePublisher());
    var webhooks = provider.GetRequiredService<StorageChangeWebhooks>();
    var before = webhooks.IsMapped;

    webhooks.MarkMapped();

    await Assert.That(before).IsFalse();
    await Assert.That(webhooks.IsMapped).IsTrue();
  }

  /// <summary>Saves the same change for every request, and answers a status of its own.</summary>
  private sealed class FakeWebhookSource(string name) : IStorageChangeWebhookSource {
    public List<StorageChangePass> Passes { get; } = [];
    public string Name { get; } = name;
    public string Provider => "fake-provider";
    public string Account => "fake-account";
    public StorageChangeCapabilities Capabilities => StorageChangeCapabilities.ObjectDeleted | StorageChangeCapabilities.Push;

    public string DescribeFix(StorageChangeCapabilities missing) => "none";

    public Task<StorageChangeBatch> ReadAsync(string? cursor, int maxChanges, CancellationToken cancellationToken) =>
      throw new NotSupportedException("nobody reads it");

    public Task AcknowledgeAsync(StorageChangeBatch batch, CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task<StorageChangeWebhookResponse> HandleAsync(
        StorageChangeWebhookRequest request, Func<StorageChangeBatch, CancellationToken, Task<StorageChangePass>> save, CancellationToken cancellationToken) {
      Passes.Add(await save(new StorageChangeBatch([FakeStorageChangeSource.Change("e1", StorageChangeKind.ObjectDeleted)], null), cancellationToken));
      return new StorageChangeWebhookResponse(299);
    }
  }
}
