// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Addressing;

/// <summary>
/// Which version of each message a service reads (#3375), told as one more name among the types it keeps:
/// <c>&lt;message key&gt;@&lt;version&gt;</c>. Everything about a keep set then holds for it: a new version changes the set's hash
/// and so travels, a service whose instances differ lists each version, and what was left out to fit is not known.
/// </summary>
/// <docs>messaging/addressed-delivery#what-a-service-advertises</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/ReaderVersionsTests.cs</tests>
internal static class ReaderVersions {
  private const char AT = '@';

  /// <summary>The name that says a service reads <paramref name="version"/> of a message.</summary>
  public static string NameOf(string key, int version) => key + AT + version.ToString(CultureInfo.InvariantCulture);

  /// <summary>
  /// Whether a service that consumes one of <paramref name="contracts"/> may read an earlier version than this one sends. A
  /// service that says nothing reads version 1, as far as anyone knows.
  /// </summary>
  /// <param name="entries">What the services known here consume, this one's other instances included.</param>
  /// <param name="contracts">This build's messages that are past version 1, by type.</param>
  public static bool IsAnyBehind(IEnumerable<ConsumerDirectoryEntry> entries, IEnumerable<KeyValuePair<Type, MessageContract>> contracts) =>
    entries.Any(entry => entry.Types.Count > contracts.Count());
}
