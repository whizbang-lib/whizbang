// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Offloads;

/// <summary>SCAFFOLD</summary>
public static class MessageBodyKeyRewrapper {
  /// <summary>SCAFFOLD</summary>
  public static Task<MessageBodyRewrapReport> RewrapAsync(IMessageBodyStore store, IMessageBodyCipher cipher, CancellationToken cancellationToken) =>
    throw new NotImplementedException($"{store}{cipher}{cancellationToken}");
}

/// <summary>SCAFFOLD</summary>
public sealed record MessageBodyRewrapReport(
  string ProviderName, string CipherName, bool StoreSupported, bool CipherSupported,
  int Rewrapped, int AlreadyCurrent, int Format1Skipped, int Failed, int OtherCipher, int NoStoredDescriptor, int Conflicts,
  IReadOnlyDictionary<string, int> RetiredKeysStillReferenced);
