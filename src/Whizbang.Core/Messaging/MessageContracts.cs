// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using System.ComponentModel;

namespace Whizbang.Core.Messaging;

/// <summary>What a message type is a version of.</summary>
/// <param name="Key">The message's key: the name of its own it was given, or the full type name it was first locked under.</param>
/// <param name="Version">The version the type writes, 1 or higher.</param>
/// <docs>fundamentals/events/message-contract-versions</docs>
public sealed record MessageContract(string Key, int Version);

/// <summary>
/// The message types that are something other than version 1 of a message named after them, registered by generated code
/// when their assembly loads. A type that isn't here is exactly that, and nothing has to be said about it on the wire.
/// </summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageContractsTests.cs</tests>
public sealed class MessageContracts {
  /// <summary>The table generated code registers in.</summary>
  public static MessageContracts Registered { get; } = new();

  private readonly Lock _gate = new();
  private readonly Dictionary<Type, (string? Key, int Version)> _declared = [];

  // What is asked: rebuilt on the first question after a registration, which happens only while assemblies load.
  private Tables? _tables;

  private sealed record Tables(
    FrozenDictionary<Type, MessageContract> ByType, FrozenDictionary<string, Type[]> ByKey, FrozenDictionary<Type, Observability.MessageContractStamp> Stamps);

  /// <summary>Registers a type's version, and its message's key when it isn't the type's own name.</summary>
  /// <param name="type">The message type.</param>
  /// <param name="version">The version it writes, 1 or higher.</param>
  /// <param name="key">The message's key, or null for the type's name, or the one <see cref="RegisterKey"/> gives.</param>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public void Register(Type type, int version, string? key = null) {
    ArgumentNullException.ThrowIfNull(type);
    ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
    _declare(type, declared => (key ?? declared.Key, version));
  }

  /// <summary>Registers the key of a message whose type was renamed since it was first locked.</summary>
  /// <param name="type">The message type, by its name now.</param>
  /// <param name="key">The message's key.</param>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public void RegisterKey(Type type, string key) {
    ArgumentNullException.ThrowIfNull(type);
    ArgumentException.ThrowIfNullOrWhiteSpace(key);
    _declare(type, declared => (key, declared.Version));
  }

  private readonly Dictionary<System.Reflection.Assembly, string> _locks = [];

  /// <summary>Registers the hash of everything an assembly's message contract locks say.</summary>
  /// <param name="assembly">The assembly the messages are in.</param>
  /// <param name="fingerprint">The hash.</param>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public void RegisterLocks(System.Reflection.Assembly assembly, string fingerprint) {
    ArgumentNullException.ThrowIfNull(assembly);
    ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
    lock (_gate) {
      _locks[assembly] = fingerprint;
    }
  }

  /// <summary>
  /// One hash of every contract of the messages in <paramref name="catalog"/> (#3375): equal in two builds that read and write
  /// each other's messages. Null when that can't be told: there are no messages, or an assembly with some has no locks.
  /// </summary>
  /// <param name="catalog">The application's messages, or null.</param>
  /// <docs>operations/startup/rolling-upgrades#the-same-message-contracts</docs>
  public string? FingerprintOf(IMessageTypeCatalog? catalog) {
    var assemblies = _assembliesOf(catalog);
    lock (_gate) {
      if (assemblies.Count == 0 || !assemblies.TrueForAll(_locks.ContainsKey)) {
        return null;
      }
      var each = assemblies.Select(a => $"{TypeNameFormatter.AssemblySimpleName(a)}={_locks[a]}").Order(StringComparer.Ordinal);
      return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', each))));
    }
  }

  /// <summary>The assemblies with messages that have no locks, by name: why <see cref="FingerprintOf"/> isn't known.</summary>
  /// <param name="catalog">The application's messages, or null.</param>
  internal IReadOnlyList<string> WithoutLocks(IMessageTypeCatalog? catalog) {
    var assemblies = _assembliesOf(catalog);
    lock (_gate) {
      return [.. assemblies.Where(a => !_locks.ContainsKey(a)).Select(static a => TypeNameFormatter.AssemblySimpleName(a) ?? "").Order(StringComparer.Ordinal)];
    }
  }

  private static List<System.Reflection.Assembly> _assembliesOf(IMessageTypeCatalog? catalog) => catalog is { IsAvailable: true }
    ? [.. catalog.GetAll().Where(static e => !string.Equals(e.Kind, PERSPECTIVE_KIND, StringComparison.Ordinal)).Select(static e => e.Type.Assembly).Distinct()]
    : [];

  private const string PERSPECTIVE_KIND = "perspective";

  /// <summary>What <paramref name="type"/> is a version of, or null for version 1 of a message named after it.</summary>
  /// <param name="type">The message type.</param>
  public MessageContract? Of(Type type) => (Volatile.Read(ref _tables) ?? _freeze()).ByType.GetValueOrDefault(type);

  /// <summary>
  /// What to put beside a payload serialized as <paramref name="type"/>, or null when there is nothing to say: version 1 of a
  /// message named after the type.
  /// </summary>
  /// <param name="type">The type the payload is serialized as.</param>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public Observability.MessageContractStamp? StampOf(Type type) => (Volatile.Read(ref _tables) ?? _freeze()).Stamps.GetValueOrDefault(type);

  /// <summary>
  /// <see cref="StampOf(Type)"/> for a payload about to be serialized, with each child's of a composite whose children are
  /// serialized in it.
  /// </summary>
  /// <param name="payload">The payload. Nothing is said of none.</param>
  internal Observability.MessageContractStamp? StampOf(object? payload) {
    if (payload is null) {
      return null;
    }
    var own = StampOf(payload.GetType());
    // A raw composite's children were written before it was, and it carries what each one said.
    if (payload is not Minting.CompositeEventBase { Inner.Count: > 0 } composite
        || Observability.MessageContractStamp.ListOf(composite.Inner.Select(child => child is null ? null : StampOf(child.GetType()))) is not { } inner) {
      return own;
    }
    return new() { Key = own?.Key, Version = own?.Version ?? 1, Inner = inner };
  }

  /// <summary>The types that are versions of the message <paramref name="key"/> names, the newest first.</summary>
  /// <param name="key">The message's key.</param>
  public IReadOnlyList<Type> TypesOf(string key) {
    ArgumentNullException.ThrowIfNull(key);
    return (Volatile.Read(ref _tables) ?? _freeze()).ByKey.TryGetValue(key, out var types) ? types : [];
  }

  /// <summary>
  /// Whether a message was written as a later version than the one this build has of its type (#3375). What this build then
  /// can't read of it is most likely a change it hasn't got yet, and the build that brings it can.
  /// </summary>
  /// <param name="storedName">The name the message is stored under.</param>
  /// <param name="contract">The version it says, or null when that isn't known: then it isn't taken for a later one.</param>
  /// <returns>False for a name no type here has: that is a gap of its own.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/InboxDispatchWorkerUndeserializablePayloadTests.cs:Dispatch_PayloadOfALaterVersionRefused_WaitsForTheNextDeployAsync</tests>
  public bool IsLaterThanThisBuilds(string storedName, Observability.MessageContractStamp? contract) =>
    contract is not null && StoredTypeResolver.TryResolve(storedName, out var type) && IsLaterThanThisBuilds(type, contract);

  /// <summary><see cref="IsLaterThanThisBuilds(string, Observability.MessageContractStamp?)"/>, for a type already found.</summary>
  /// <param name="type">The type the message is read as.</param>
  /// <param name="contract">The version it says, or null when that isn't known.</param>
  public bool IsLaterThanThisBuilds(Type type, Observability.MessageContractStamp? contract) => contract?.Version > (StampOf(type)?.Version ?? 1);

  /// <summary>Every type here that is past the first version of its message.</summary>
  internal IEnumerable<KeyValuePair<Type, MessageContract>> PastTheFirst =>
    (Volatile.Read(ref _tables) ?? _freeze()).ByType.Where(static c => c.Value.Version > 1);

  /// <summary>Each message past its first version here, with the latest version this build has of it.</summary>
  internal IReadOnlyCollection<MessageContract> GetLatestPastTheFirst() =>
    [.. PastTheFirst.GroupBy(static c => c.Value.Key, StringComparer.Ordinal).Select(static m => new MessageContract(m.Key, m.Max(static c => c.Value.Version)))];

  // Two generators know one half each, the key or the version, and no order is promised between them.
  private void _declare(Type type, Func<(string? Key, int Version), (string? Key, int Version)> with) {
    lock (_gate) {
      _declared[type] = with(_declared.GetValueOrDefault(type, (null, 1)));
      Volatile.Write(ref _tables, null);
    }
  }

  // Rebuilt under the gate, so it holds every registration made before it; one made after it drops it again.
  private Tables _freeze() {
    lock (_gate) {
      var byType = _declared.ToFrozenDictionary(
        static e => e.Key, static e => new MessageContract(e.Value.Key ?? TypeNameFormatter.GetFullName(TypeNameFormatter.Format(e.Key)), e.Value.Version));
      var byKey = byType.GroupBy(static e => e.Value.Key, StringComparer.Ordinal)
        .ToFrozenDictionary(static g => g.Key, static g => g.OrderByDescending(static e => e.Value.Version).Select(static e => e.Key).ToArray(), StringComparer.Ordinal);
      // One instance per type: every message of it carries the same.
      var stamps = byType.ToFrozenDictionary(static e => e.Key, static e => new Observability.MessageContractStamp {
        Key = e.Value.Key == TypeNameFormatter.GetFullName(TypeNameFormatter.Format(e.Key)) ? null : e.Value.Key,
        Version = e.Value.Version,
      });
      var tables = new Tables(byType, byKey, stamps);
      Volatile.Write(ref _tables, tables);
      return tables;
    }
  }
}
