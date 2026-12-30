// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Storage.AzureBlob;

/// <summary>
/// The changes one Event Grid delivery carries (#3241), read with <see cref="JsonDocument"/> (no serializer, no reflection):
/// a single event or an array of them, in the Event Grid schema or the CloudEvents 1.0 schema. Only the events the source
/// reports become changes: <c>Microsoft.Storage.BlobCreated</c>, a write, since it cannot tell a new blob from an overwrite;
/// <c>Microsoft.Storage.BlobDeleted</c>; and <c>Microsoft.Storage.BlobRenamed</c> when the account has the hierarchical
/// namespace. Every other event (a directory or tier event, an event of another account) is passed over.
/// </summary>
/// <docs>fundamentals/storage/azure-blob-change-events#the-event-grid-source</docs>
/// <tests>tests/Whizbang.Storage.AzureBlob.Tests/AzureBlobEventGridSourceTests.cs</tests>
internal static class AzureBlobEventGridMapping {
  internal const string BLOB_CREATED = "Microsoft.Storage.BlobCreated";
  internal const string BLOB_DELETED = "Microsoft.Storage.BlobDeleted";
  internal const string BLOB_RENAMED = "Microsoft.Storage.BlobRenamed";
  private const string STORAGE_ACCOUNTS = "/storageAccounts/";

  /// <summary>The changes <paramref name="body"/> carries, or the reason it is not a storage event delivery.</summary>
  /// <param name="body">The delivery's body.</param>
  /// <param name="account">The source's account; another account's events are passed over.</param>
  /// <param name="renames">Whether renames are reported (the account has the hierarchical namespace).</param>
  /// <param name="error">Why the body is not a delivery, when it is not.</param>
  /// <returns>The changes, or <see langword="null"/> with <paramref name="error"/> set.</returns>
  internal static IReadOnlyList<StorageChange>? Parse(BinaryData body, string account, bool renames, out string? error) {
    error = null;
    JsonDocument document;
    try {
      document = JsonDocument.Parse(body.ToMemory());
    } catch (JsonException ex) {
      error = "The body is not JSON: " + ex.Message;
      return null;
    }
    using (document) {
      var root = document.RootElement;
      var changes = new List<StorageChange>();
      if (root.ValueKind == JsonValueKind.Array) {
        foreach (var item in root.EnumerateArray()) {
          if (!_add(item, account, renames, changes, out error)) {
            return null;
          }
        }
        return changes;
      }
      return _add(root, account, renames, changes, out error) ? changes : null;
    }
  }

  /// <summary>
  /// The code of an Event Grid subscription's handshake, an array of one <c>SubscriptionValidationEvent</c>, or
  /// <see langword="null"/> when <paramref name="body"/> carries none.
  /// </summary>
  /// <param name="body">The delivery's body.</param>
  /// <returns>The code.</returns>
  internal static string? ValidationCode(BinaryData body) {
    try {
      using var document = JsonDocument.Parse(body.ToMemory());
      var root = document.RootElement;
      var first = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().FirstOrDefault() : default;
      return first.ValueKind == JsonValueKind.Object && first.TryGetProperty("data", out var data) ? _string(data, "validationCode") : null;
    } catch (JsonException) {
      // Parse says why, for the log.
      return null;
    }
  }

  // One event: added when it is one the source reports; false, with the reason, when it is not an event at all.
  private static bool _add(JsonElement item, string account, bool renames, List<StorageChange> changes, out string? error) {
    error = null;
    // CloudEvents name the fields differently; both carry the same storage data.
    var cloud = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("specversion", out _);
    var type = _string(item, cloud ? "type" : "eventType");
    var id = _string(item, "id");
    var time = _string(item, cloud ? "time" : "eventTime");
    var topic = _string(item, cloud ? "source" : "topic");
    if (type is null || id is null || time is null || topic is null
        || !DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var occurredAt)) {
      error = "The body is not an Event Grid or CloudEvents event: it needs a type, an id, a time and a topic (or source).";
      return false;
    }
    if (!string.Equals(_accountOf(topic), account, StringComparison.OrdinalIgnoreCase)) {
      return true;
    }
    var data = item.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : default;
    var change = type switch {
      BLOB_CREATED => _written(item, data, account),
      BLOB_DELETED => _deleted(item, data, account),
      BLOB_RENAMED when renames => _renamed(data, account),
      _ => null,
    };
    if (change is not null) {
      changes.Add(change with { OccurredAt = occurredAt, ProviderEventId = id, Position = _string(data, "sequencer") });
    }
    return true;
  }

  private static StorageChange? _written(JsonElement item, JsonElement data, string account) =>
    AzureBlobChangeSubjects.Parse(_string(item, "subject"), account) is { } location
      ? new StorageChange {
        Kind = StorageChangeKind.ObjectWritten,
        Location = location,
        OccurredAt = default,
        ProviderEventId = string.Empty,
        ETag = _string(data, "eTag"),
        Size = _number(data, "contentLength"),
        ContentType = _string(data, "contentType"),
      }
      : null;

  private static StorageChange? _deleted(JsonElement item, JsonElement data, string account) =>
    AzureBlobChangeSubjects.Parse(_string(item, "subject"), account) is { } location
      ? new StorageChange {
        Kind = StorageChangeKind.ObjectDeleted,
        Location = location,
        OccurredAt = default,
        ProviderEventId = string.Empty,
        ContentType = _string(data, "contentType"),
      }
      : null;

  private static StorageChange? _renamed(JsonElement data, string account) =>
    AzureBlobChangeSubjects.FromUrl(_string(data, "destinationUrl"), account) is { } location
      && AzureBlobChangeSubjects.FromUrl(_string(data, "sourceUrl"), account) is { } previous
      ? new StorageChange {
        Kind = StorageChangeKind.ObjectRenamed,
        Location = location,
        PreviousLocation = previous,
        OccurredAt = default,
        ProviderEventId = string.Empty,
      }
      : null;

  // ".../providers/Microsoft.Storage/storageAccounts/{account}": the account an event's topic names.
  private static string? _accountOf(string topic) {
    var at = topic.IndexOf(STORAGE_ACCOUNTS, StringComparison.OrdinalIgnoreCase);
    if (at < 0) {
      return null;
    }
    var name = topic[(at + STORAGE_ACCOUNTS.Length)..];
    var slash = name.IndexOf('/', StringComparison.Ordinal);
    return slash < 0 ? name : name[..slash];
  }

  private static long? _number(JsonElement element, string name) =>
    element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
      && value.TryGetInt64(out var number)
      ? number
      : null;

  private static string? _string(JsonElement element, string name) =>
    element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
      ? value.GetString()
      : null;
}
