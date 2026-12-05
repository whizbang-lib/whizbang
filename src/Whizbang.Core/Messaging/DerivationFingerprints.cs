// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// Keeps, for each message instance the dispatcher derived an id for, the fingerprint of that derivation's inputs (#2832).
/// </summary>
internal static class DerivationFingerprints {
  /// <summary>Records that <paramref name="message"/> was given <paramref name="id"/>, derived with <paramref name="fingerprint"/>.</summary>
  internal static void Record(object message, Guid id, int fingerprint) =>
    throw new NotSupportedException($"Not implemented yet: {message} {id} {fingerprint}");

  /// <summary>The fingerprint recorded for <paramref name="message"/> under <paramref name="id"/>, or null.</summary>
  internal static int? Of(object? message, Guid id) =>
    throw new NotSupportedException($"Not implemented yet: {message} {id}");
}
