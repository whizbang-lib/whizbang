// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Contracts;

/// <summary>One serialized member of a message or of a type it contains.</summary>
/// <param name="Name">The name it has in JSON.</param>
/// <param name="Type">
/// What it holds: a simple name (<c>guid</c>, <c>decimal</c>), a collection (<c>list&lt;string&gt;</c>), or a type the
/// shape describes, in braces (<c>{Domain.Money}</c>).
/// </param>
/// <param name="Required">Whether a document without it is refused.</param>
/// <param name="Nullable">Whether it may hold null.</param>
/// <param name="Default">What it holds when a document leaves it out, or null for its type's own default.</param>
/// <param name="StreamId">Whether it names the message's stream.</param>
/// <param name="Protected">The class of protected data it holds, with its purpose when it has one, or null.</param>
/// <param name="Ignored">The condition under which it isn't written, or null when it always is.</param>
/// <param name="Formerly">
/// The names a member of a carried type is also read under, in order, or null. Left out of the lock, an older message's value
/// could be lost later without any check noticing.
/// </param>
/// <param name="Member">Its C# name when that isn't its JSON name, or null. A note for writing the type back: no part of the shape.</param>
/// <param name="Attributes">
/// Whizbang's attributes on it that say nothing about its JSON, as C#, or null. A note like <paramref name="Member"/>.
/// </param>
public sealed record ContractField(
  string Name,
  string Type,
  bool Required = false,
  bool Nullable = false,
  string? Default = null,
  bool StreamId = false,
  string? Protected = null,
  string? Ignored = null,
  string? Formerly = null,
  string? Member = null,
  EquatableArray<string>? Attributes = null);

/// <summary>One of the types a member declared as a base type or an interface may hold.</summary>
/// <param name="Value">The value of <c>$type</c> it is written with, which finds it again when the document is read.</param>
/// <param name="Type">The type, in braces.</param>
public sealed record ContractVariant(string Value, string Type);

/// <summary>A type the message contains, described once however often it is used.</summary>
/// <param name="Name">Its full name: a label for the reader. Renaming the type doesn't change the shape.</param>
/// <param name="Kind"><c>object</c>, <c>enum</c> or <c>converter</c>.</param>
/// <param name="Fields">An object's members, by name.</param>
/// <param name="Members">An enum's members, as <c>Name=value</c>.</param>
/// <param name="Converter">The JSON converter that writes it, whose output the shape can't see into.</param>
/// <param name="Variants">The types that stand in for a base type or an interface, or null when it has none.</param>
public sealed record ContractType(
  string Name,
  string Kind,
  EquatableArray<ContractField> Fields,
  EquatableArray<string> Members,
  string? Converter = null,
  EquatableArray<ContractVariant>? Variants = null);

/// <summary>
/// Everything about a message that a reader of its JSON depends on: its members, and every type they contain. Two builds
/// of one message have the same <see cref="Hash"/> exactly when a reader can't tell their JSON apart, so the order of
/// members, comments and the names of nested types don't count.
/// </summary>
/// <param name="Kind"><c>event</c>, <c>command</c> or <c>message</c>.</param>
/// <param name="Fields">The message's own members, by name.</param>
/// <param name="Types">The types it contains, by name.</param>
/// <param name="Attributes">
/// Whizbang's attributes on the message that say nothing about its JSON, as C#, or null. They are notes for writing the type
/// back (<c>whizbang contracts restore</c>), so changing one changes neither the hash nor the version.
/// </param>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractShapeReaderTests.cs</tests>
public sealed record MessageContractShape(
  string Kind,
  EquatableArray<ContractField> Fields,
  EquatableArray<ContractType> Types,
  EquatableArray<string>? Attributes = null) {

  /// <summary>The SHA-256 of the shape's canonical text (<see cref="MessageContractShapeText"/>), in hexadecimal.</summary>
  public string Hash {
    get {
      using var sha = System.Security.Cryptography.SHA256.Create();
      var hash = new StringBuilder(64);
      foreach (var b in sha.ComputeHash(Encoding.UTF8.GetBytes(MessageContractShapeText.Of(this)))) {
        hash.Append(b.ToString("x2", CultureInfo.InvariantCulture));
      }
      return hash.ToString();
    }
  }
}
