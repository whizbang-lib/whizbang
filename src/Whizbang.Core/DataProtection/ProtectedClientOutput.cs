// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The JSON options a response or a push to a caller is written with: each protected member of a message or a perspective
/// model carries the value the caller was given, never the envelope it is stored and transported in.
/// </summary>
/// <remarks>
/// <para>
/// The generated JSON contracts put the sealing converter on every protected member, so every options built from them
/// (<see cref="JsonContextRegistry.CreateCombinedOptions()"/>, which the event store, the outbox and inbox and every
/// transport write with, and the persistence profile the perspective pipeline writes rows with) seal it. Output that
/// leaves the service toward a caller is written with these options instead, which take that converter off each
/// protected member, so the member is written as the value the object holds: in a flow that names keys or not, and with
/// no key needed. The SignalR and FastEndpoints registrations use them; a host writing a response another way calls
/// <see cref="ForClients"/> on its options.
/// </para>
/// <para>
/// A value the caller sends is read as written: a request is the caller's value, which the pipeline seals when it stores
/// or sends it.
/// </para>
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#the-field-envelope</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedClientOutputTests.cs</tests>
public static class ProtectedClientOutput {
  /// <summary>The framework's combined options, for output to a caller.</summary>
  /// <returns>New options.</returns>
  public static JsonSerializerOptions CreateOptions() => JsonContextRegistry.CreateCombinedOptions().ForClients();

  /// <summary>
  /// Makes <paramref name="options"/> write each protected member as its value, keeping its contract resolver.
  /// </summary>
  /// <param name="options">Options that are not yet in use, with a contract resolver.</param>
  /// <returns>The same options.</returns>
  /// <exception cref="InvalidOperationException">The options have no contract resolver.</exception>
  public static JsonSerializerOptions ForClients(this JsonSerializerOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    var resolver = options.TypeInfoResolver ?? throw new InvalidOperationException(
      "The JSON options have no TypeInfoResolver to write protected members for callers with. Set one before calling ForClients().");
    options.TypeInfoResolver = resolver.WithAddedModifier(Open);
    return options;
  }

  /// <summary>Takes the sealing converter off each protected member of <paramref name="typeInfo"/>.</summary>
  /// <param name="typeInfo">A contract the resolver built.</param>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static void Open(JsonTypeInfo typeInfo) {
    ArgumentNullException.ThrowIfNull(typeInfo);
    foreach (var property in typeInfo.Properties.Where(static p => p.CustomConverter is IProtectedMemberConverter)) {
      property.CustomConverter = null;
    }
  }
}

/// <summary>The converter the generator attaches to a protected member: what <see cref="ProtectedClientOutput"/> takes off.</summary>
/// <docs>fundamentals/security/subject-data-protection#the-field-envelope</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedClientOutputTests.cs</tests>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IProtectedMemberConverter {
  /// <summary>The member, as registered.</summary>
  ProtectedMember Member { get; }
}
