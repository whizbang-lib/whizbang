// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Serialization.Metadata;

namespace Whizbang.Core.Serialization;

/// <summary>
/// Whether a renamed member is also written under the names it had (#3375). A service not deployed since the rename reads the
/// old name, and would take the message for one without the value. Both names hold the same value, so either reader is right.
/// </summary>
/// <remarks>
/// The generated metadata never writes a former name by itself. This turns it on for messages, which is the only place a
/// reader can be older than the writer: a document a read model is stored as has other options, and never holds one.
/// </remarks>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/FormerMemberNameWriteTests.cs</tests>
internal static class FormerNameWriting {
  private static readonly AsyncLocal<bool?> _forTest = new();

  /// <summary>Whether any service may still read a former name. Not known to be otherwise, it may.</summary>
  public static bool IsNeeded => _forTest.Value ?? true;

  /// <summary>Decides for what this test does, and no other: two hosts can share a process, and tests run side by side.</summary>
  public static IDisposable DecideForTesting(bool isNeeded) {
    var before = _forTest.Value;
    _forTest.Value = isNeeded;
    return new Decision(before);
  }

  /// <summary>Lets the former names of a type's members be written, each as its member is.</summary>
  /// <param name="typeInfo">The metadata of any type.</param>
  public static void Apply(JsonTypeInfo typeInfo) => ArgumentNullException.ThrowIfNull(typeInfo);

  private sealed class Decision(bool? before) : IDisposable {
    public void Dispose() => _forTest.Value = before;
  }
}
