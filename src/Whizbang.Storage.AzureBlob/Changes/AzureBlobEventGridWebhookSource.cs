// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Storage.AzureBlob;

/// <summary>
/// Storage changes Event Grid posts straight to an HTTPS endpoint of the service (#3241), with no queue between: any instance
/// answers a delivery, and answers that it was taken only once its events are saved. It reports what the Event Grid queue
/// source reports, reads the same two schemas, and answers both schemas' handshakes.
/// </summary>
/// <remarks>
/// <para>
/// The status decides what Event Grid does next (https://learn.microsoft.com/azure/event-grid/delivery-and-retry). 200: saved,
/// now or by an earlier delivery. 503: not saved, deliver again. 400 (not an event) and 413 (too large): never deliver again,
/// since the same body fails every time. 401: the caller did not prove who it is; Event Grid does not deliver again either.
/// </para>
/// <para>
/// The caller is checked before the body is read, for every request but one: the CloudEvents handshake is an <c>OPTIONS</c>
/// request that carries no proof by design. Its answer is the same for everyone and says nothing of this service.
/// </para>
/// </remarks>
/// <docs>fundamentals/storage/azure-blob-change-events#the-webhook-source</docs>
/// <tests>tests/Whizbang.Storage.AzureBlob.Tests/AzureBlobEventGridWebhookSourceTests.cs</tests>
internal sealed partial class AzureBlobEventGridWebhookSource : IStorageChangeWebhookSource {
  /// <summary>
  /// The largest body read. Event Grid keeps a batch under 1 MB unless a single event is larger, and a storage event is a few
  /// kilobytes, so no delivery of them comes near it.
  /// </summary>
  internal const int MAX_REQUEST_BYTES = 2 * 1024 * 1024;

  private const string BEARER = "Bearer ";
  private const string SUBSCRIPTION_VALIDATION = "SubscriptionValidation";

  private readonly AzureBlobChangeOptions _options;
  private readonly IAzureBlobWebhookAuthentication _callers;
  private readonly ILogger _logger;

  /// <summary>Creates the source.</summary>
  /// <param name="account">The storage account's name; another account's events are passed over.</param>
  /// <param name="options">The account's facts.</param>
  /// <param name="callers">Decides who may post.</param>
  /// <param name="logger">Logs each request it does not take.</param>
  internal AzureBlobEventGridWebhookSource(
      string account, AzureBlobChangeOptions options, IAzureBlobWebhookAuthentication callers, ILogger<AzureBlobEventGridWebhookSource> logger) {
    _options = options;
    _callers = callers;
    _logger = logger;
    Account = account;
    Name = $"{AzureBlobArchiveObjectStore.PROVIDER_NAME}:{account}:event-grid-webhook";
    Capabilities = AzureBlobEventGridCapabilities.For(options);
  }

  /// <inheritdoc />
  public string Name { get; }

  /// <inheritdoc />
  public string Provider => AzureBlobArchiveObjectStore.PROVIDER_NAME;

  /// <inheritdoc />
  public string Account { get; }

  /// <inheritdoc />
  public StorageChangeCapabilities Capabilities { get; }

  /// <inheritdoc />
  public string DescribeFix(StorageChangeCapabilities missing) => AzureBlobEventGridCapabilities.DescribeFix(missing);

  /// <inheritdoc />
  /// <remarks>There is nothing to read: Event Grid brings each change.</remarks>
  public Task<StorageChangeBatch> ReadAsync(string? cursor, int maxChanges, CancellationToken cancellationToken) =>
    Task.FromResult(StorageChangeBatch.Empty(null));

  /// <inheritdoc />
  /// <remarks>The status of the answer is the acknowledgment.</remarks>
  public Task AcknowledgeAsync(StorageChangeBatch batch, CancellationToken cancellationToken) => Task.CompletedTask;

  /// <inheritdoc />
  public async Task<StorageChangeWebhookResponse> HandleAsync(
      StorageChangeWebhookRequest request, Func<StorageChangeBatch, CancellationToken, Task<StorageChangePass>> save, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(request);
    ArgumentNullException.ThrowIfNull(save);
    if (string.Equals(request.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase)) {
      return _consent(request.Header("WebHook-Request-Origin"));
    }
    try {
      if (await _callers.RefusalAsync(_bearer(request.Header("Authorization")), cancellationToken).ConfigureAwait(false) is { } refusal) {
        LogRefused(_logger, Name, refusal);
        return new StorageChangeWebhookResponse(401);
      }
      if (await _readBodyAsync(request.Body, cancellationToken).ConfigureAwait(false) is not { } body) {
        LogTooLarge(_logger, Name, MAX_REQUEST_BYTES);
        return new StorageChangeWebhookResponse(413);
      }
      if (request.Header("aeg-event-type") == SUBSCRIPTION_VALIDATION && AzureBlobEventGridMapping.ValidationCode(body) is { } code) {
        return new StorageChangeWebhookResponse(200) { Json = _validationResponse(code) };
      }
      if (AzureBlobEventGridMapping.Parse(body, Account, _options.HierarchicalNamespace, out var error) is not { } changes) {
        LogUnreadable(_logger, Name, error!);
        return new StorageChangeWebhookResponse(400);
      }
      var pass = await save(new StorageChangeBatch(changes, null), cancellationToken).ConfigureAwait(false);
      return new StorageChangeWebhookResponse(pass.PositionMoved ? 503 : 200);
    } catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
      // Canceled, the caller is gone and there is nobody to answer.
      LogFailed(_logger, ex, Name);
      return new StorageChangeWebhookResponse(503);
    }
  }

  // The CloudEvents handshake (HTTP 1.1 Web Hooks for Event Delivery, section 4): this endpoint agrees to be posted to. The
  // agreement lets nobody in: every delivery still proves who sends it.
  private static StorageChangeWebhookResponse _consent(string? origin) =>
    string.IsNullOrWhiteSpace(origin)
      ? new StorageChangeWebhookResponse(400)
      : new StorageChangeWebhookResponse(200) {
        Headers = new Dictionary<string, string> {
          ["WebHook-Allowed-Origin"] = origin,
          ["WebHook-Allowed-Rate"] = "*",
          ["Allow"] = "POST",
        },
      };

  private static string? _bearer(string? authorization) =>
    authorization?.StartsWith(BEARER, StringComparison.OrdinalIgnoreCase) == true ? authorization[BEARER.Length..].Trim() : null;

  // The whole body, or null once it passes the bound: no more than that is ever read.
  private static async Task<BinaryData?> _readBodyAsync(Stream body, CancellationToken cancellationToken) {
    await using var read = new MemoryStream();
    var buffer = ArrayPool<byte>.Shared.Rent(81920);
    try {
      int count;
      while ((count = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0) {
        if (read.Length + count > MAX_REQUEST_BYTES) {
          return null;
        }
        await read.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
      }
      return BinaryData.FromBytes(read.ToArray());
    } finally {
      ArrayPool<byte>.Shared.Return(buffer);
    }
  }

  private static string _validationResponse(string code) {
    using var json = new MemoryStream();
    using (var writer = new Utf8JsonWriter(json)) {
      writer.WriteStartObject();
      writer.WriteString("validationResponse", code);
      writer.WriteEndObject();
    }
    return Encoding.UTF8.GetString(json.ToArray());
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Storage changes: a request to source {Source} was refused (401), because {Reason}; Event Grid does not deliver a refused event again")]
  static partial void LogRefused(ILogger logger, string source, string reason);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "Storage changes: a delivery to source {Source} has more than {Bytes} bytes and was not taken (413)")]
  static partial void LogTooLarge(ILogger logger, string source, int bytes);

  [LoggerMessage(EventId = 3, Level = LogLevel.Warning,
    Message = "Storage changes: a delivery to source {Source} is not an Event Grid storage event and was not taken (400): {Reason}")]
  static partial void LogUnreadable(ILogger logger, string source, string reason);

  [LoggerMessage(EventId = 4, Level = LogLevel.Warning,
    Message = "Storage changes: a delivery to source {Source} was not saved; Event Grid is asked to deliver it again (503)")]
  static partial void LogFailed(ILogger logger, Exception exception, string source);
}
