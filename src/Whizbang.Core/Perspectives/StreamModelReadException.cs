// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// A stream's model could not be read as of its latest events (#2640): an Apply threw while a later event was folded, or
/// the row changed under every read. Transient: the read is not answered with the stored row, which may not hold the
/// stream's latest events, so the message whose receptor asked is retried rather than decided on a stale model.
/// </summary>
/// <docs>fundamentals/perspectives/fold-on-read#when-the-read-fails</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RunnerBase/RunnerBaseStreamFoldTests.cs:FoldAsync_AnApplyThatThrows_ThrowsATransientReadErrorNamingTheStreamAsync</tests>
public sealed class StreamModelReadException : Exception {
  /// <summary>Creates the exception with the framework's default message.</summary>
  public StreamModelReadException()
      : base("A stream's model could not be read as of its latest events. The read is transient; retry the message.") {
  }

  /// <summary>Creates the exception with <paramref name="message"/>.</summary>
  /// <param name="message">The message.</param>
  public StreamModelReadException(string message)
      : base(message) {
  }

  /// <summary>Creates the exception with <paramref name="message"/> and the exception that caused it.</summary>
  /// <param name="message">The message.</param>
  /// <param name="innerException">The exception that caused it.</param>
  public StreamModelReadException(string message, Exception innerException)
      : base(message, innerException) {
  }

  /// <summary>Creates the exception for a read of <paramref name="modelType"/> on <paramref name="streamId"/>.</summary>
  /// <param name="modelType">The model whose read failed.</param>
  /// <param name="streamId">The stream whose model was read.</param>
  /// <param name="eventId">The event whose Apply threw, or null when no Apply failed.</param>
  /// <param name="reason">What went wrong, in a sentence.</param>
  /// <param name="innerException">The exception the Apply threw, or null.</param>
  public StreamModelReadException(Type modelType, Guid streamId, Guid? eventId, string reason, Exception? innerException = null)
      : base(_message(modelType, streamId, reason), innerException) {
    ModelType = modelType;
    StreamId = streamId;
    EventId = eventId;
  }

  /// <summary>The model whose read failed.</summary>
  public Type? ModelType { get; }

  /// <summary>The stream whose model was read.</summary>
  public Guid StreamId { get; }

  /// <summary>The event whose Apply threw, or null when no Apply failed.</summary>
  public Guid? EventId { get; }

  private static string _message(Type modelType, Guid streamId, string reason) {
    ArgumentNullException.ThrowIfNull(modelType);
    return string.Format(
      CultureInfo.InvariantCulture,
      "The {0} of stream {1} could not be read as of its latest events: {2} The read is transient; retry the message.",
      TypeNameFormatter.SimpleName(modelType), streamId, reason);
  }
}
