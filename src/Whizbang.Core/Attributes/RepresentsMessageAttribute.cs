// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Attributes;

/// <summary>
/// Declares that this type stands for a message another service sends, so the service can read it without referencing the
/// sender's code. The type declares the members it needs; every other one is ignored.
/// </summary>
/// <remarks>
/// It is for reading only. What is stored is always the sender's name and payload. When the service also has the real type,
/// the real type is used. A message without one of this type's required members is refused.
/// </remarks>
/// <example>
/// <code>
/// [RepresentsMessage("Domain.Events.CartCreated, Domain.Contracts", Version = 2)]
/// public sealed record CartForShipping : IEvent {
///   [StreamId] public required Guid CartId { get; init; }
///   public string? CouponCode { get; init; }
/// }
/// </code>
/// </example>
/// <param name="message">
/// The name the message is sent and stored under: its sender's full type name and assembly, <c>Namespace.Type, Assembly</c>.
/// The assembly matters because subscriptions and stored events are matched by the whole name. Repeat the attribute for a
/// message that is sent from more than one assembly.
/// </param>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
/// <tests>tests/Whizbang.Generators.Tests/Analyzers/RepresentsMessageAnalyzerTests.cs</tests>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
public sealed class RepresentsMessageAttribute(string message) : Attribute {
  /// <summary>The name the message is sent and stored under.</summary>
  public string Message { get; } = message;

  /// <summary>The version this type reads, or 0 for any version no other type claims.</summary>
  public int Version { get; set; }
}
