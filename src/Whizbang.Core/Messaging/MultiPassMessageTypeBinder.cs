// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Three-pass cascade implementation of <see cref="IMessageTypeBinder"/>. Caches each
/// resolution, hit or miss, up to <see cref="Capacity"/> names, so repeat lookups are O(1)
/// regardless of which pass produced the original answer.
/// </summary>
/// <remarks>
/// Every pass resolves through the type names generated JSON contexts register
/// (<see cref="JsonContextRegistry"/>), never by reflection over loaded assemblies (#3137): under trimming
/// and native AOT a type found only by name may have been removed, while a registered type is rooted by
/// its generated registration. Nothing is lost by it: the only use of a bound type is to read the message
/// with metadata a registered context provides, so an unregistered type could not have been read anyway.
/// </remarks>
/// <docs>fundamentals/serialization/type-binding</docs>
#pragma warning disable RS0030 // the shared resolver: resolving a type from a name is its whole job (#2267)
[TypeNameAuthority]   // the shared resolver: a type from a name a publisher wrote (#2267)
public sealed class MultiPassMessageTypeBinder : IMessageTypeBinder {
  /// <summary>The most names a binder remembers unless constructed with another capacity.</summary>
  public const int DEFAULT_CAPACITY = 4096;

  private readonly ConcurrentDictionary<string, (Type? Type, MessageTypeBinderPass Pass)> _cache = new(StringComparer.Ordinal);

  /// <summary>Creates a binder that remembers at most <see cref="DEFAULT_CAPACITY"/> names.</summary>
  public MultiPassMessageTypeBinder() : this(DEFAULT_CAPACITY) {
  }

  /// <summary>Creates a binder that remembers at most <paramref name="capacity"/> names.</summary>
  /// <param name="capacity">The most names cached; past it, names still resolve but are not remembered.</param>
  /// <remarks>
  /// The names come from message senders, and one type has endless spellings (pass 3 ignores the
  /// assembly part), so an unbounded cache would let a sender grow memory without limit.
  /// </remarks>
  public MultiPassMessageTypeBinder(int capacity) {
    ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
    Capacity = capacity;
  }

  /// <summary>The most names this binder caches.</summary>
  public int Capacity { get; }

  /// <summary>How many names are cached now.</summary>
  internal int CachedCount => _cache.Count;

  /// <inheritdoc />
  public Type? Bind(string assemblyQualifiedName) => BindWithDiagnostics(assemblyQualifiedName).Type;

  /// <inheritdoc />
  public (Type? Type, MessageTypeBinderPass Pass) BindWithDiagnostics(string assemblyQualifiedName) {
    if (string.IsNullOrEmpty(assemblyQualifiedName)) {
      return (null, MessageTypeBinderPass.Miss);
    }

    if (_cache.TryGetValue(assemblyQualifiedName, out var cached)) {
      return cached;
    }

    var result = _resolve(assemblyQualifiedName);
    // Count is a snapshot, so concurrent callers can overshoot by a few entries; the bound holds to
    // within the number of threads binding at once.
    if (_cache.Count < Capacity) {
      _cache[assemblyQualifiedName] = result;
    }
    return result;
  }

  private static (Type? Type, MessageTypeBinderPass Pass) _resolve(string assemblyQualifiedName) {
    // Registered names are kept without Version/Culture/PublicKeyToken, so one lookup serves passes 1 and 2; which
    // pass it was is whether the sender's metadata, if any, is the loaded type's own.
    var normalized = EventTypeMatchingHelper.NormalizeTypeName(assemblyQualifiedName);
    if (JsonContextRegistry.TryGetTypeByName(normalized, out var registered)) {
      var exact = string.Equals(normalized, assemblyQualifiedName, StringComparison.Ordinal)
        || string.Equals(TypeNameFormatter.AssemblyQualifiedName(registered), assemblyQualifiedName, StringComparison.Ordinal);
      return (registered, exact ? MessageTypeBinderPass.ExactStrongName : MessageTypeBinderPass.AssemblySimpleName);
    }

    // Pass 3: the full name alone across every registered name, ignoring the declared assembly (an assembly rename).
    if (JsonContextRegistry.TryGetTypeByFullName(EventTypeMatchingHelper.ExtractTypeFullName(normalized), out var renamed)) {
      return (renamed, MessageTypeBinderPass.TypeFullNameAcrossAssemblies);
    }

    return (null, MessageTypeBinderPass.Miss);
  }
}
#pragma warning restore RS0030
