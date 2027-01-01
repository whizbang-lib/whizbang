// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;

namespace Whizbang.Core.Attributes;

/// <summary>
/// A JSON name a member had before it was renamed, on a type that messages carry (an address, a line of an order). Messages
/// written before the rename are read into the member under it. A message sent or stored has the value under both names for as
/// long as a service that reads it may not have the new one.
/// </summary>
/// <remarks>
/// A carried type has no versions of its own: each message that carries it has, and a rename inside it needs a new version of
/// every one of them, as any change does. A message's own members say the same with <see cref="InVersionsAttribute"/>, which
/// also says in which versions. Repeat the attribute for a member that was renamed more than once.
/// </remarks>
/// <param name="name">The name as it was in JSON.</param>
/// <example>
/// <code>
/// public sealed record Address {
///   [FormerName("Street")]
///   public required string FirstLine { get; init; }
/// }
/// </code>
/// </example>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/FormerMemberNameReadTests.cs</tests>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = true, Inherited = true)]
public sealed class FormerNameAttribute(string name) : Attribute {
  /// <summary>The name as it was in JSON.</summary>
  public string Name { get; } = name;
}
