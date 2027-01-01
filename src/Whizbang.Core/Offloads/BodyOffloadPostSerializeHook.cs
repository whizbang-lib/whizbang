// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Offloads;

/// <summary>
/// Post-serialize hook that implements the claim-check (body offload)
/// pattern. When the serialized bytes exceed
/// <see cref="MessageBodyOffloadOptions.SizeThresholdBytes"/> OR the
/// transport's <c>MaxMessageSizeBytes</c>, this hook:
///
/// <list type="number">
///   <item>Uploads the original bytes to the configured <see cref="IMessageBodyStore"/></item>
///   <item>Builds a claim envelope: same metadata as the original (MessageId, Hops, DispatchContext, source-service stamps), payload = <see cref="BodyClaimEnvelopePayload"/></item>
///   <item>Re-serializes the claim envelope using the supplied <see cref="JsonSerializerOptions"/></item>
///   <item>Adds <c>whizbang.is-claim: true</c>, <c>whizbang.body-store: &lt;providerName&gt;</c>, and <c>whizbang.original-type: &lt;typeName&gt;</c> to destination metadata so receivers can detect and rehydrate</item>
/// </list>
///
/// On the receiver side, the rehydrate flow uses these headers to fetch
/// the original body via the matching provider and deserialize it as
/// <c>whizbang.original-type</c>.
/// </summary>
/// <remarks>
/// Runs at <see cref="Order"/> = 1000 so simpler hooks (size measurement,
/// compression) see the original bytes. Encryption / signing (Order 2000+)
/// runs after offload and covers the small claim envelope on the wire; it
/// cannot cover the body, which has already left the process. A body that
/// must not reach the store in the clear is sealed by the configured
/// <see cref="IMessageBodyCipher"/> inside this hook, before the upload
/// (issue #704).
/// </remarks>
/// <docs>fundamentals/offloads/message-body-store</docs>
/// <remarks>Builds the hook. <see cref="IServiceProvider"/> is used to resolve the keyed body store at invocation time so options changes don't require DI rebuild.</remarks>
public sealed partial class BodyOffloadPostSerializeHook(
    IServiceProvider serviceProvider,
    IOptionsMonitor<MessageBodyOffloadOptions> options) : IPostSerializeHook {
#pragma warning disable CA1707
  /// <summary>Destination metadata key set to <c>true</c> when the wire bytes are a claim envelope.</summary>
  public const string IS_CLAIM_METADATA_KEY = "whizbang.is-claim";

  /// <summary>Destination metadata key carrying the body-store provider name.</summary>
  public const string BODY_STORE_METADATA_KEY = "whizbang.body-store";

  /// <summary>Destination metadata key carrying the assembly-qualified original envelope type name.</summary>
  public const string ORIGINAL_TYPE_METADATA_KEY = "whizbang.original-type";
#pragma warning restore CA1707

  private readonly IServiceProvider _serviceProvider = serviceProvider;
  private readonly IOptionsMonitor<MessageBodyOffloadOptions> _options = options;

  /// <inheritdoc />
  public int Order => 1000;

  /// <inheritdoc />
  public async Task<PostSerializeResult> RunAsync(PostSerializeContext context, CancellationToken cancellationToken) {
    var opts = _options.CurrentValue;

    // No provider configured → never offload. Caller (transport) will hit
    // wire-ceiling failures on its own if the message is too big; the
    // publish strategy decides whether to hard-fail or let the transport
    // raise.
    if (string.IsNullOrWhiteSpace(opts.ProviderName)) {
      return PostSerializeResult.PassThrough();
    }

    var size = context.SerializedBytes.Length;
    var underAppThreshold = size < opts.SizeThresholdBytes;
    var underTransportCeiling = context.TransportMaxMessageSizeBytes is not long max || size <= max;

    if (underAppThreshold && underTransportCeiling) {
      return PostSerializeResult.PassThrough();
    }

    var store = _serviceProvider.GetKeyedService<IMessageBodyStore>(opts.ProviderName)
      ?? throw new InvalidOperationException(
        $"MessageBodyOffloadOptions.ProviderName = '{opts.ProviderName}' but no IMessageBodyStore was registered under that key. " +
        "Register via services.AddWhizbangMessageBodyStore<T>(name) (or a typed wrapper like AddWhizbangInMemoryOffload(name)) before the offload hook runs.");

    // Seal INSIDE the offload path (issue #704): the store must never receive plaintext, and a hook
    // slot cannot guarantee that (a hook at 2000 runs after the upload; one at 500 holds only while
    // nobody registers between 500 and 1000). The claim hash covers the STORED bytes, so the
    // receiver verifies before it decrypts.
    var bytesToStore = context.SerializedBytes;
    MessageBodyCipherDescriptor? descriptor = null;
    if (!string.IsNullOrWhiteSpace(opts.CipherName)) {
      var cipher = _serviceProvider.GetKeyedService<IMessageBodyCipher>(opts.CipherName)
        ?? throw new InvalidOperationException(
          $"MessageBodyOffloadOptions.CipherName = '{opts.CipherName}' but no IMessageBodyCipher was registered under that key. " +
          "Register via services.AddWhizbangMessageBodyCipher<T>(name) or AddWhizbangAesGcmBodyCipher(name, ...) before the offload hook runs.");
      var sealedBody = await cipher.SealAsync(bytesToStore, cancellationToken);
      bytesToStore = sealedBody.Bytes;
      descriptor = sealedBody.Descriptor;
    }

    // The descriptor is also kept beside the body (#2792), so a re-wrap can move it to a newer key without the claim.
    var uploadOptions = new MessageBodyUploadOptions { Cipher = descriptor };
    var claim = await store.UploadAsync(bytesToStore, context.ContentType, uploadOptions, cancellationToken);
    if (descriptor is not null) {
      claim = claim with { Cipher = descriptor };
    }

    // Ledger the claim so the passive expiry sweep can find this blob by QUERY instead of a
    // container listing. This is the database's only record of the blob: the claim envelope exists
    // only on the wire, and the wh_outbox and wh_inbox rows hold the full body, never the claim. The
    // store mints the key during upload, so the insert cannot precede the PUT: a crash in the gap between
    // them orphans one blob into the provider-side backstop's territory, which is recoverable.
    // Bookkeeping must never block dispatch: a failed insert is logged and the offload proceeds.
    await _recordClaimAsync(claim, cancellationToken);

    // Observe the offload (bounded dimensions: message type + namespace — never message IDs).
    var metrics = _serviceProvider.GetService<TransportMetrics>();
    if (metrics is not null) {
      var typeTag = new KeyValuePair<string, object?>("message.type", Whizbang.Core.TypeNameFormatter.GetPayloadFullName(context.EnvelopeType));
      var nsTag = new KeyValuePair<string, object?>("message.namespace", Whizbang.Core.TypeNameFormatter.GetPayloadNamespace(context.EnvelopeType));
      metrics.BodyOffloadCount.Add(1, typeTag, nsTag);
      metrics.BodyOffloadBytes.Record(size, typeTag, nsTag);
    }

    var claimPayload = new BodyClaimEnvelopePayload(claim, context.ContentType, context.EnvelopeType);
    var claimEnvelope = BuildClaimEnvelope(context.Envelope, claimPayload);
#pragma warning disable RS0030 // versioned on purpose: the claim envelope's type, which a receiver resolves the envelope from (#2267)
    var claimEnvelopeType = TypeNameFormatter.AssemblyQualifiedName(claimEnvelope.GetType());
#pragma warning restore RS0030

    var typeInfo = context.JsonOptions.GetTypeInfo(claimEnvelope.GetType());

    var claimJson = JsonSerializer.Serialize(claimEnvelope, typeInfo);
    var claimBytes = Encoding.UTF8.GetBytes(claimJson);

    var addedMetadata = new Dictionary<string, JsonElement> {
      [IS_CLAIM_METADATA_KEY] = JsonElement.Parse("true"),
      [BODY_STORE_METADATA_KEY] = JsonElement.Parse(_jsonQuote(opts.ProviderName)),
      [ORIGINAL_TYPE_METADATA_KEY] = JsonElement.Parse(_jsonQuote(context.EnvelopeType)),
    };

    return new PostSerializeResult {
      NewEnvelope = claimEnvelope,
      NewEnvelopeType = claimEnvelopeType,
      NewSerializedBytes = claimBytes,
      NewContentType = context.ContentType,
      AdditionalDestinationMetadata = addedMetadata,
    };
  }

  /// <summary>
  /// Writes the ledger row through a coordinator from a scope of its own. This hook is a singleton and a driver may
  /// register the coordinator scoped, so one taken from the root provider throws under scope validation, or is shared by
  /// every publish without it (#3468). The body is already uploaded, so nothing but cancellation leaves this method.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Tests/Offloads/BodyOffloadPostSerializeHookTests.cs:RunAsync_ScopedCoordinator_EachOffloadUsesItsOwnScopeAndEndsItAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/Offloads/BodyOffloadPostSerializeHookTests.cs:RunAsync_CoordinatorCannotBeBuilt_OffloadStillProceedsAsync</tests>
  private async Task _recordClaimAsync(MessageBodyClaim claim, CancellationToken cancellationToken) {
    try {
      await using var scope = _serviceProvider.CreateAsyncScope();
      var coordinator = scope.ServiceProvider.GetService<Whizbang.Core.Messaging.IWorkCoordinator>();
      if (coordinator is not null) {
        await coordinator.RecordOffloadClaimAsync(claim.StorageKey, claim.ProviderName, cancellationToken);
      }
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      var logger = _serviceProvider.GetService<ILogger<BodyOffloadPostSerializeHook>>();
      if (logger is not null) {
        LogLedgerInsertFailed(logger, ex, claim.StorageKey, claim.ProviderName);
      }
    }
  }

  /// <summary>
  /// Hand-rolled JSON string-literal builder so we don't reach for
  /// reflection-based JsonSerializer.Serialize&lt;string&gt;, which trips
  /// IL2026 in AOT mode. Escapes the four chars that matter for
  /// metadata header values: backslash, quote, newline, tab.
  /// </summary>
  private static string _jsonQuote(string value) {
    var sb = new StringBuilder(value.Length + 2);
    sb.Append('"');
    foreach (var c in value) {
      switch (c) {
        case '\\': sb.Append("\\\\"); break;
        case '"': sb.Append("\\\""); break;
        case '\n': sb.Append("\\n"); break;
        case '\r': sb.Append("\\r"); break;
        case '\t': sb.Append("\\t"); break;
        default:
          if (c < 0x20) {
            sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"\\u{(int)c:X4}");
          } else {
            sb.Append(c);
          }
          break;
      }
    }
    sb.Append('"');
    return sb.ToString();
  }

  /// <summary>
  /// Constructs a claim envelope that preserves the original envelope's
  /// identity, journey, and source-service stamps; only the payload
  /// changes. Routing-visible properties (Subject derived from the
  /// original type elsewhere) are unaffected.
  /// </summary>
  internal static MessageEnvelope<BodyClaimEnvelopePayload> BuildClaimEnvelope(
      IMessageEnvelope original,
      BodyClaimEnvelopePayload payload) {
    return new MessageEnvelope<BodyClaimEnvelopePayload> {
      Version = original.Version,
      DispatchContext = original.DispatchContext,
      MessageId = original.MessageId,
      Payload = payload,
      Hops = original.Hops,
      ReceptorInvocations = original.ReceptorInvocations,
      SourceServiceId = original.SourceServiceId,
      SourceCommitSequence = original.SourceCommitSequence,
      CausedByServiceId = original.CausedByServiceId,
      CausedByCommitSequence = original.CausedByCommitSequence,
      // #1627: the claim replaces the body, not the event's place in its stream.
      PredecessorCommitSequence = original.PredecessorCommitSequence,
      PredecessorType = original.PredecessorType,
      SourceStreamVersion = original.SourceStreamVersion,
      DerivationFingerprint = original.DerivationFingerprint,   // #2832: the claim replaces the body, not the identity
      // #3216: nor a composite's child positions, which a large composite (the one that is offloaded) needs most.
      InnerSourceCommitSequences = original.InnerSourceCommitSequences.AsPositionList(),
      InnerSourceStreamVersions = original.InnerSourceStreamVersions.AsPositionList(),
      Priority = original.Priority,   // the claim replaces the body, not the scheduling decision
    };
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Offload-claim ledger insert failed for {StorageKey} on provider '{ProviderName}'; the blob falls to the provider-side lifecycle backstop")]
  private static partial void LogLedgerInsertFailed(ILogger logger, Exception ex, string storageKey, string providerName);
}
