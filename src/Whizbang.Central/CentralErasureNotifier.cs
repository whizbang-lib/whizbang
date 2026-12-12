// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Observability;
using Whizbang.Core.Transports;

namespace Whizbang.Central;

/// <summary>
/// Publishes the erasure feed's head on the broker after a destroy commits (#3066), so idle services learn of an erasure
/// at once: <see cref="CentralEndpoints"/> calls it after a destroy another service asked for, and the central service's
/// own <see cref="ISubjectEraser"/> after one it made in process. The notification carries only the sequence; every
/// service pulls the feed itself.
/// </summary>
/// <remarks>
/// With no transport registered it publishes nothing, and services poll. A failure (the head cannot be read, the broker
/// refuses or is down) never fails the destroy, which has committed: it is logged and counted, and the feed and polling
/// still reach every service.
/// </remarks>
internal sealed partial class CentralErasureNotifier : ISubjectErasureAnnouncer {
  private readonly Func<ITransport?> _transport;
  private readonly ISubjectKeyStore _store;
  private readonly IServiceInstanceProvider? _instance;
  private readonly TimeProvider _time;
  private readonly SubjectDataProtectionMetrics _metrics;
  private readonly ILogger _logger;

  internal CentralErasureNotifier(Func<ITransport?> transport, ISubjectKeyStore store, IServiceInstanceProvider? instance,
      TimeProvider time, SubjectDataProtectionMetrics metrics, ILogger<CentralErasureNotifier>? logger) {
    _transport = transport;
    _store = store;
    _instance = instance;
    _time = time;
    _metrics = metrics;
    _logger = logger ?? NullLogger<CentralErasureNotifier>.Instance;
  }

  /// <inheritdoc />
  public async ValueTask AnnounceAsync(CancellationToken cancellationToken = default) {
    if (_transport() is not { } transport) {
      return;
    }
    try {
      var head = await _store.GetErasureSequenceAsync(cancellationToken).ConfigureAwait(false);
      await transport.PublishAsync(SubjectErasureTopic.Envelope(new SubjectErasureNotice(head), _instance, _time.GetUtcNow()),
        SubjectErasureTopic.PublishDestination(), SubjectErasureTopic.EnvelopeType, cancellationToken: cancellationToken).ConfigureAwait(false);
      _metrics.CountNoticePublished();
    } catch (Exception ex) {
      // The destroy has committed: a notification that cannot go out is reported, and the feed still reaches everyone.
      _metrics.CountNoticePublishFailed();
      LogNotPublished(_logger, ex);
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Central service: the erasure notification for a committed destroy was not published; services learn of it from the feed on their next key call or poll")]
  static partial void LogNotPublished(ILogger logger, Exception exception);
}
