// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;

namespace Whizbang.Central;

/// <summary>What the central service logs (#2852): every refusal names who and why, and every destroy is logged beside its audit record.</summary>
internal static partial class CentralLog {
  [LoggerMessage(Level = LogLevel.Warning, Message = "Central service refused a token request: {Reason}")]
  internal static partial void TokenRefused(ILogger logger, string reason);

  [LoggerMessage(Level = LogLevel.Warning, Message = "Central service could not fetch a trusted issuer's signing keys")]
  internal static partial void IssuerUnavailable(ILogger logger, Exception exception);

  [LoggerMessage(Level = LogLevel.Warning, Message = "Central service refused {Operation} to {Caller}: it lacks {Grant}")]
  internal static partial void Forbidden(ILogger logger, string operation, string caller, string grant);

  [LoggerMessage(Level = LogLevel.Information, Message = "Central service re-wrapped {Count} keys under {KeyEncryptionKey}; {Remaining} remain")]
  internal static partial void KeysRewrapped(ILogger logger, long count, string keyEncryptionKey, long remaining);

  [LoggerMessage(Level = LogLevel.Warning, Message = "Central service's key migration met a key no configured backend unwraps")]
  internal static partial void KeyUnreadable(ILogger logger, Exception exception);

  [LoggerMessage(Level = LogLevel.Information, Message = "Central service destroyed {Count} keys for {Caller} ({Identity}), audit record {Audit}")]
  internal static partial void Destroyed(ILogger logger, int count, string caller, string identity, long audit);

  [LoggerMessage(Level = LogLevel.Information, Message = "Central service rotated {Count} keys for {Caller} ({Identity})")]
  internal static partial void Rotated(ILogger logger, int count, string caller, string identity);

  [LoggerMessage(Level = LogLevel.Information, Message = "Central service retired {Count} key versions for {Caller} ({Identity})")]
  internal static partial void VersionsRetired(ILogger logger, int count, string caller, string identity);
}
