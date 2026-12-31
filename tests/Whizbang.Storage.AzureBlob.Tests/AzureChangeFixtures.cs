// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using Azure;
using Azure.Core;
using Azure.Messaging.ServiceBus;
using Azure.Storage.Blobs.ChangeFeed;
using Azure.Storage.Blobs.Models;

namespace Whizbang.Storage.AzureBlob.Tests;

/// <summary>
/// The recorded payloads the Azure change sources are tested against (#3241), embedded in this assembly: Event Grid
/// deliveries in the Event Grid and CloudEvents schemas, and change feed records, each turned into the Azure SDK's own types
/// (a Service Bus received message, a change feed event built with the SDK's model factory).
/// </summary>
internal static class AzureChangeFixtures {
  public const string ACCOUNT = "acct1";

  /// <summary>The body of one recorded Event Grid delivery, by file name under <c>Fixtures/EventGrid</c>.</summary>
  public static BinaryData EventGrid(string name) => BinaryData.FromString(_read("EventGrid." + name));

  /// <summary>A Service Bus delivery of <paramref name="body"/>, as the receiver hands it over.</summary>
  public static ServiceBusReceivedMessage Delivery(BinaryData body, string messageId) =>
    ServiceBusModelFactory.ServiceBusReceivedMessage(body: body, messageId: messageId, deliveryCount: 1);

  /// <summary>Every recorded change feed record, in the feed's order, as the SDK's events.</summary>
  [SuppressMessage("Performance", "CA1869", Justification = "Read once per test.")]
  public static List<BlobChangeFeedEvent> ChangeFeedRecords() {
    using var document = JsonDocument.Parse(_read("ChangeFeed.records.json"));
    return [.. document.RootElement.EnumerateArray().Select(_record)];
  }

  private static BlobChangeFeedEvent _record(JsonElement record) {
    var data = record.GetProperty("data");
    ChangeFeedEventPreviousInfo? previous = null;
    if (data.TryGetProperty("previousInfo", out var p)) {
      // SoftDeleteSnapshot, WasBlobSoftDeleted, NewBlobVersion, OldBlobVersion, PreviousTier.
      previous = BlobChangeFeedModelFactory.ChangeFeedEventPreviousInfo(
        _string(p, "SoftDeleteSnapshot"), false, _string(p, "NewBlobVersion"), _string(p, "OldBlobVersion"), _tier(_string(p, "PreviousTier")));
    }
    // The record's data, in the order the model factory takes it: operation, client request id, request id, ETag, content
    // type, content length, blob type, blob version, container version, access tier, content offset, destination, source,
    // url, recursive, sequencer, previous info, snapshot, updated properties, long-running operation, updated tags.
    var eventData = BlobChangeFeedModelFactory.BlobChangeFeedEventData(
      data.GetProperty("api").GetString(),
      _string(data, "clientRequestId"),
      Guid.Parse(data.GetProperty("requestId").GetString()!),
      new ETag(data.GetProperty("etag").GetString()!),
      _string(data, "contentType"),
      data.GetProperty("contentLength").GetInt64(),
      BlobType.Block,
      _string(data, "blobVersion"),
      _string(data, "containerVersion"),
      _tier(_string(data, "blobTier")),
      0,
      null,
      null,
      null,
      false,
      _string(data, "sequencer"),
      previous,
      _string(data, "snapshot"),
      null,
      null,
      null);
    // Topic, subject, event type, event time, id, data, schema version, metadata version.
    return BlobChangeFeedModelFactory.BlobChangeFeedEvent(
      record.GetProperty("topic").GetString(),
      record.GetProperty("subject").GetString(),
      new BlobChangeFeedEventType(record.GetProperty("eventType").GetString()!),
      DateTimeOffset.Parse(record.GetProperty("eventTime").GetString()!, CultureInfo.InvariantCulture),
      Guid.Parse(record.GetProperty("id").GetString()!),
      eventData,
      record.GetProperty("schemaVersion").GetInt64(),
      "1");
  }

  private static AccessTier? _tier(string? tier) => tier is null ? default(AccessTier?) : new AccessTier(tier);

  private static string? _string(JsonElement element, string name) =>
    element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

  private static string _read(string name) {
    using var stream = typeof(AzureChangeFixtures).Assembly.GetManifestResourceStream("Whizbang.Storage.AzureBlob.Tests.Fixtures." + name)
      ?? throw new InvalidOperationException("No embedded fixture " + name);
    using var reader = new StreamReader(stream);
    return reader.ReadToEnd();
  }
}

/// <summary>
/// The account's change feed as the SDK would page it, over recorded records: a continuation token is the number of
/// records before it, and a start time skips the records before it.
/// </summary>
internal sealed class RecordedChangeFeedClient(IReadOnlyList<BlobChangeFeedEvent> records) : BlobChangeFeedClient {
  public List<string> Calls { get; } = [];

  public override AsyncPageable<BlobChangeFeedEvent> GetChangesAsync() {
    Calls.Add("beginning");
    return new Pages(records, 0);
  }

  public override AsyncPageable<BlobChangeFeedEvent> GetChangesAsync(string continuationToken) {
    Calls.Add("continue " + continuationToken);
    return new Pages(records, int.Parse(continuationToken, CultureInfo.InvariantCulture));
  }

  public override AsyncPageable<BlobChangeFeedEvent> GetChangesAsync(DateTimeOffset? start = null, DateTimeOffset? end = null) {
    Calls.Add("from " + start?.ToString("O", CultureInfo.InvariantCulture));
    var at = records.TakeWhile(r => r.EventTime < start).Count();
    return new Pages(records, at);
  }

  /// <summary>As the SDK's own pages do: they take a continuation token only through <c>GetChangesAsync(string)</c>.</summary>
  public static void RefuseContinuation(string? continuationToken) {
    if (continuationToken is not null) {
      throw new ArgumentException("continuationToken not supported.  Use BlobChangeFeedClient.GetChangesAsync(string) instead", nameof(continuationToken));
    }
  }

  private sealed class Pages(IReadOnlyList<BlobChangeFeedEvent> records, int start) : AsyncPageable<BlobChangeFeedEvent> {
    public override async IAsyncEnumerable<Page<BlobChangeFeedEvent>> AsPages(string? continuationToken = null, int? pageSizeHint = null) {
      RefuseContinuation(continuationToken);
      var at = start;
      var size = pageSizeHint ?? 100;
      await Task.CompletedTask;
      while (true) {
        List<BlobChangeFeedEvent> page = [.. records.Skip(at).Take(size)];
        at += page.Count;
        yield return Page<BlobChangeFeedEvent>.FromValues(page, at.ToString(CultureInfo.InvariantCulture), new NoResponse());
        if (page.Count == 0) {
          yield break;
        }
      }
    }
  }
}

/// <summary>A response with nothing in it, for a recorded page.</summary>
internal sealed class NoResponse : Response {
  public override int Status => 200;
  public override string ReasonPhrase => "OK";
  public override Stream? ContentStream { get; set; }
  public override string ClientRequestId { get; set; } = string.Empty;
  public override void Dispose() { }
  protected override bool ContainsHeader(string name) => false;
  protected override IEnumerable<HttpHeader> EnumerateHeaders() => [];
  protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value) {
    value = null;
    return false;
  }
  protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values) {
    values = null;
    return false;
  }
}

/// <summary>
/// The Event Grid subscription's queue as a peek-lock receiver over recorded deliveries: a delivery received and not yet
/// completed or dead-lettered is locked (not received again), a completed one is gone, a dead-lettered one is kept aside.
/// </summary>
internal sealed class RecordedQueueReceiver(string queue, params ServiceBusReceivedMessage[] deliveries) : ServiceBusReceiver {
  private readonly List<ServiceBusReceivedMessage> _waiting = [.. deliveries];

  public override string EntityPath => queue;
  public List<ServiceBusReceivedMessage> Locked { get; } = [];
  public List<ServiceBusReceivedMessage> Completed { get; } = [];
  public List<(ServiceBusReceivedMessage Message, string Reason, string? Description)> DeadLettered { get; } = [];
  public List<(int Max, TimeSpan? Wait)> Receives { get; } = [];

  public override Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveMessagesAsync(
      int maxMessages, TimeSpan? maxWaitTime = null, CancellationToken cancellationToken = default) {
    Receives.Add((maxMessages, maxWaitTime));
    List<ServiceBusReceivedMessage> taken = [.. _waiting.Take(maxMessages)];
    _waiting.RemoveRange(0, taken.Count);
    Locked.AddRange(taken);
    return Task.FromResult<IReadOnlyList<ServiceBusReceivedMessage>>(taken);
  }

  public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default) {
    Locked.Remove(message);
    Completed.Add(message);
    return Task.CompletedTask;
  }

  public override Task DeadLetterMessageAsync(ServiceBusReceivedMessage message, string deadLetterReason, string? deadLetterErrorDescription = null,
      CancellationToken cancellationToken = default) {
    Locked.Remove(message);
    DeadLettered.Add((message, deadLetterReason, deadLetterErrorDescription));
    return Task.CompletedTask;
  }

  /// <summary>Lets every locked delivery's lock expire, so Service Bus delivers it again.</summary>
  public void ExpireLocks() {
    _waiting.InsertRange(0, Locked);
    Locked.Clear();
  }
}
