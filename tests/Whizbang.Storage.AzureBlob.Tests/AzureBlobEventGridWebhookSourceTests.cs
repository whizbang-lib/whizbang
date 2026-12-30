// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Whizbang.Core.StorageChanges;
using Whizbang.Testing.Contracts;

namespace Whizbang.Storage.AzureBlob.Tests;

/// <summary>
/// #3241: the webhook source answers Event Grid's requests. A delivery is answered 200 only once it is saved; what a retry
/// can fix is answered 503, which Event Grid delivers again; what can never be read is answered 400 or 413, which it does
/// not. The caller is checked before the body is read. Both schemas' handshakes are answered.
/// </summary>
/// <code-under-test>src/Whizbang.Storage.AzureBlob/Changes/AzureBlobEventGridWebhookSource.cs</code-under-test>
/// <code-under-test>src/Whizbang.Storage.AzureBlob/Changes/AzureBlobEventGridMapping.cs</code-under-test>
/// <code-under-test>src/Whizbang.Storage.AzureBlob/Changes/AzureBlobEventGridCapabilities.cs</code-under-test>
/// <docs>fundamentals/storage/azure-blob-change-events#the-webhook-source</docs>
public class AzureBlobEventGridWebhookSourceTests {
  private const string PROOF = "the-proof";

  internal static readonly BinaryData[] Bodies = [
    AzureChangeFixtures.EventGrid("blob-deleted.eventgrid.json"), AzureChangeFixtures.EventGrid("blob-deleted.cloudevents.json"),
    AzureChangeFixtures.EventGrid("blob-renamed.eventgrid.json"), AzureChangeFixtures.EventGrid("blob-created.eventgrid.json"),
  ];

  private sealed class Harness {
    public FakeLogger<AzureBlobEventGridWebhookSource> Logger { get; } = new();
    public List<StorageChangeBatch> Saved { get; } = [];
    public Exception? SaveFails { get; set; }
    public bool PositionMoved { get; set; }
    public CancellationTokenSource Caller { get; } = new();
    public AzureBlobEventGridWebhookSource Source { get; }

    public Harness(Exception? cannotTell = null, bool hierarchicalNamespace = true) =>
      Source = new AzureBlobEventGridWebhookSource(AzureChangeFixtures.ACCOUNT,
        new AzureBlobChangeOptions { Source = AzureBlobChangeSource.EventGridWebhook, HierarchicalNamespace = hierarchicalNamespace },
        new ProofAuthentication(cannotTell), Logger);

    public Task<StorageChangeWebhookResponse> PostAsync(Stream body, string? authorization = "Bearer " + PROOF, string? eventType = "Notification") =>
      SendAsync("POST", body, name => name switch {
        "Authorization" => authorization,
        "aeg-event-type" => eventType,
        _ => null,
      });

    public Task<StorageChangeWebhookResponse> SendAsync(string method, Stream body, Func<string, string?> header) =>
      Source.HandleAsync(new StorageChangeWebhookRequest(method, header, body), (batch, _) => {
        if (SaveFails is { } failure) {
          throw failure;
        }
        Saved.Add(batch);
        return Task.FromResult(new StorageChangePass(Source.Name, batch.Changes.Count, batch.Changes.Count, 0, 0, null, PositionMoved));
      }, Caller.Token);
  }

  /// <summary>Lets in the one proof, or cannot tell.</summary>
  private sealed class ProofAuthentication(Exception? cannotTell) : IAzureBlobWebhookAuthentication {
    public ValueTask<string?> RefusalAsync(string? bearer, CancellationToken cancellationToken) {
      if (cannotTell is not null) {
        throw cannotTell;
      }
      return ValueTask.FromResult(bearer == PROOF ? null : "it proved nothing");
    }
  }

  private static MemoryStream _array(params BinaryData[] events) => new(Encoding.UTF8.GetBytes($"[{string.Join(',', events.Select(static e => e.ToString()))}]"));

  private static MemoryStream _text(string body) => new(Encoding.UTF8.GetBytes(body));

  [Test]
  public async Task ADelivery_IsAnswered200_OnceItsChangesAreSaved_InBothSchemasAsync() {
    var harness = new Harness();

    var answer = await harness.PostAsync(_array(Bodies));

    await Assert.That(answer.StatusCode).IsEqualTo(200);
    await Assert.That(answer.Json).IsNull();
    await Assert.That(harness.Saved.Single().Changes).IsEquivalentTo(AzureBlobEventGridSourceTests.ExpectedWithHierarchicalNamespace(),
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(harness.Saved.Single().Cursor).IsNull();
    await Assert.That(harness.Logger.Collector.Count).IsEqualTo(0);
  }

  [Test]
  public async Task WhatWasNotSaved_IsAnswered503_SoEventGridDeliversItAgainAsync() {
    var failing = new Harness { SaveFails = new InvalidOperationException("the database is away") };
    var moved = new Harness { PositionMoved = true };
    var cannotTell = new Harness(cannotTell: new HttpRequestException("the keys cannot be read"));

    var failed = await failing.PostAsync(_array(Bodies));
    var notSaved = await moved.PostAsync(_array(Bodies));
    var undecided = await cannotTell.PostAsync(_array(Bodies));

    await Assert.That(failed).IsEqualTo(new StorageChangeWebhookResponse(503) { Headers = failed.Headers });
    await Assert.That(failing.Logger.LatestRecord.Exception).IsSameReferenceAs(failing.SaveFails);
    await Assert.That(notSaved.StatusCode).IsEqualTo(503);
    await Assert.That(undecided.StatusCode).IsEqualTo(503).Because("a caller that could not be checked was not refused, and what is refused is lost");
    await Assert.That(cannotTell.Saved).IsEmpty();
  }

  [Test]
  public async Task ACallerThatLeft_IsNotAnsweredAsync() {
    var harness = new Harness { SaveFails = new OperationCanceledException() };
    await harness.Caller.CancelAsync();

    await Assert.That(async () => await harness.PostAsync(_array(Bodies))).Throws<OperationCanceledException>();
  }

  [Test]
  [Arguments("not json", "not JSON")]
  [Arguments("[{\"hello\":\"world\"}]", "needs a type")]
  [Arguments("", "not JSON")]
  public async Task ABodyThatIsNotAnEvent_IsAnswered400_WhichEventGridDoesNotDeliverAgainAsync(string body, string reason) {
    var harness = new Harness();

    var answer = await harness.PostAsync(_text(body));

    await Assert.That(answer.StatusCode).IsEqualTo(400);
    await Assert.That(answer.Json).IsNull();
    await Assert.That(harness.Logger.LatestRecord.Message).Contains(reason);
    await Assert.That(harness.Saved).IsEmpty();
  }

  [Test]
  public async Task ABodyPastTheBound_IsAnswered413_AndNotReadToItsEndAsync() {
    var harness = new Harness();
    await using var atTheBound = _text("[]" + new string(' ', AzureBlobEventGridWebhookSource.MAX_REQUEST_BYTES - 2));
    await using var past = new MemoryStream(new byte[AzureBlobEventGridWebhookSource.MAX_REQUEST_BYTES * 2]);

    var taken = await harness.PostAsync(atTheBound);
    var tooLarge = await harness.PostAsync(past);

    await Assert.That(taken.StatusCode).IsEqualTo(200);
    await Assert.That(tooLarge.StatusCode).IsEqualTo(413);
    await Assert.That(past.Position).IsLessThan(past.Length).Because("no more than the bound is held in memory, whatever is sent");
    await Assert.That(harness.Logger.LatestRecord.Message).Contains("413");
  }

  [Test]
  [Arguments(null)]
  [Arguments("Bearer another")]
  [Arguments("Basic " + PROOF)]
  public async Task ACallerThatProvesNothing_IsAnswered401_BeforeTheBodyIsRead_AndLearnsNothingAsync(string? authorization) {
    var harness = new Harness();
    await using var body = _array(Bodies);
    await using var handshake = _validation();

    var refused = await harness.PostAsync(body, authorization);
    var refusedHandshake = await harness.PostAsync(handshake, authorization, "SubscriptionValidation");

    foreach (var answer in new[] { refused, refusedHandshake }) {
      await Assert.That(answer.StatusCode).IsEqualTo(401);
      await Assert.That(answer.Json).IsNull();
      await Assert.That(answer.Headers).IsEmpty();
    }
    await Assert.That(body.Position).IsEqualTo(0);
    await Assert.That(handshake.Position).IsEqualTo(0).Because("Event Grid proves itself in its validation request too");
    await Assert.That(harness.Logger.LatestRecord.Level).IsEqualTo(LogLevel.Warning);
    await Assert.That(harness.Logger.LatestRecord.Message).Contains("it proved nothing").And.DoesNotContain("another");
  }

  private static MemoryStream _validation(string data = """{"validationCode":"512d38b6-\"q\"","validationUrl":"https://example.invalid"}""") => _text($$"""
    [{"id":"2d1781af-3a4c-4d7c-bd0c-e34b19da4e66","topic":"/subscriptions/x","subject":"","data":{{data}},
      "eventType":"Microsoft.EventGrid.SubscriptionValidationEvent","eventTime":"2026-12-20T09:29:00Z","metadataVersion":"1","dataVersion":"1"}]
    """);

  [Test]
  public async Task TheEventGridSchemasHandshake_IsAnsweredWithItsCodeAsync() {
    var harness = new Harness();

    var answer = await harness.PostAsync(_validation(), eventType: "SubscriptionValidation");

    await Assert.That(answer.StatusCode).IsEqualTo(200).Because("Event Grid takes no other status for the handshake");
    await Assert.That(JsonElement.Parse(answer.Json!).GetProperty("validationResponse").GetString()).IsEqualTo("512d38b6-\"q\"");
    await Assert.That(harness.Saved).IsEmpty();
  }

  [Test]
  [Arguments("not json")]
  [Arguments("{}")]
  [Arguments("[]")]
  [Arguments("[1]")]
  [Arguments("[{}]")]
  [Arguments("[{\"data\":{}}]")]
  public async Task AHandshakeWithNoCode_IsNotAnsweredWithOneAsync(string body) {
    var answer = await new Harness().PostAsync(_text(body), eventType: "SubscriptionValidation");

    await Assert.That(answer.Json).IsNull();
    await Assert.That(answer.StatusCode).IsEqualTo(body == "[]" ? 200 : 400);
  }

  [Test]
  public async Task TheCloudEventsHandshake_IsAnsweredWithTheOriginItNames_AndNoProofAskedAsync() {
    var harness = new Harness(cannotTell: new InvalidOperationException("must not be asked"));

    var agreed = await harness.SendAsync("options", Stream.Null, static name => name == "WebHook-Request-Origin" ? "eventgrid.azure.net" : null);
    var noOrigin = await harness.SendAsync("OPTIONS", Stream.Null, static _ => null);

    await Assert.That(agreed.StatusCode).IsEqualTo(200);
    await Assert.That(agreed.Headers["WebHook-Allowed-Origin"]).IsEqualTo("eventgrid.azure.net");
    await Assert.That(agreed.Headers["WebHook-Allowed-Rate"]).IsEqualTo("*");
    await Assert.That(agreed.Headers["Allow"]).IsEqualTo("POST");
    await Assert.That(agreed.Json).IsNull();
    await Assert.That(noOrigin.StatusCode).IsEqualTo(400);
    await Assert.That(noOrigin.Headers).IsEmpty();
  }

  [Test]
  public async Task TheSource_ReportsWhatTheEventGridQueueSourceDoes_AndHasNothingToReadAsync() {
    var source = new Harness().Source;
    var flat = new Harness(hierarchicalNamespace: false).Source;

    var read = await source.ReadAsync(null, 10, default);

    await Assert.That(source.Name).IsEqualTo("azure-blob:acct1:event-grid-webhook");
    await Assert.That(source.Capabilities).IsEqualTo(StorageChangeCapabilities.ObjectWritten | StorageChangeCapabilities.ObjectDeleted
      | StorageChangeCapabilities.ObjectRenamed | StorageChangeCapabilities.Push);
    await Assert.That(flat.Capabilities.HasFlag(StorageChangeCapabilities.ObjectRenamed)).IsFalse();
    await Assert.That(read.Changes).IsEmpty();
    await Assert.That(async () => await source.HandleAsync(null!, null!, default)).Throws<ArgumentNullException>();
    await Assert.That(async () => await source.HandleAsync(new StorageChangeWebhookRequest("POST", static _ => null, Stream.Null), null!, default))
      .Throws<ArgumentNullException>();
  }
}

/// <summary>
/// #3241: the webhook source passes the provider contract. What the contract reads is what each of the recorded requests
/// saves, one request at a time; everything else is the source's own.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#the-provider-contract</docs>
[InheritsTests]
public sealed class AzureBlobEventGridWebhookSourceContractTests : StorageChangeSourceContractTests {
  /// <inheritdoc />
  protected override Task<StorageChangeSourceScenario> CreateScenarioAsync() => Task.FromResult(new StorageChangeSourceScenario(
    new RequestsAsReads(new AzureBlobEventGridWebhookSource(AzureChangeFixtures.ACCOUNT, new AzureBlobChangeOptions {
      Source = AzureBlobChangeSource.EventGridWebhook,
      HierarchicalNamespace = true,
    }, new SharedSecretAuthentication("s", null), new FakeLogger<AzureBlobEventGridWebhookSource>())),
    AzureBlobEventGridSourceTests.ExpectedWithHierarchicalNamespace()));

  private sealed class RequestsAsReads(AzureBlobEventGridWebhookSource source) : IStorageChangeSource {
    private readonly Queue<BinaryData> _requests = new(AzureBlobEventGridWebhookSourceTests.Bodies);

    public string Name => source.Name;
    public string Provider => source.Provider;
    public string Account => source.Account;
    public StorageChangeCapabilities Capabilities => source.Capabilities;

    public string DescribeFix(StorageChangeCapabilities missing) => source.DescribeFix(missing);

    public Task AcknowledgeAsync(StorageChangeBatch batch, CancellationToken cancellationToken) => source.AcknowledgeAsync(batch, cancellationToken);

    public async Task<StorageChangeBatch> ReadAsync(string? cursor, int maxChanges, CancellationToken cancellationToken) {
      if (!_requests.TryDequeue(out var body)) {
        return await source.ReadAsync(cursor, maxChanges, cancellationToken);
      }
      StorageChangeBatch? saved = null;
      await using var stream = body.ToStream();
      _ = await source.HandleAsync(new StorageChangeWebhookRequest("POST", static name => name == "Authorization" ? "Bearer s" : null, stream),
        (batch, _) => {
          saved = batch;
          return Task.FromResult(new StorageChangePass(source.Name, 1, 1, 0, 0, null));
        }, cancellationToken);
      return saved!;
    }
  }
}
