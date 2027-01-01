// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.Messaging;

/// <summary>
/// The names other services use for messages this one has under an earlier name (#3375): a message renamed by a service that was
/// deployed first arrives under a name nothing here was built with, and says which message it is by its key. Once learned, the
/// name is one more former name of the type: what reads, queues, subscribes to or rebuilds the message finds it. It is the same
/// for a message this service has no type for and only represents (<c>[RepresentsMessage]</c>), by the name it is represented under.
/// </summary>
/// <remarks>
/// Only a name nothing here knows is learned, and only for a key that is a message's here or a represented one's, so what a sender says can't change
/// what a name already means. The names come from outside, so there is a limit to them. They are never put in the generated
/// tables, nor among the representations, which other code takes as the build's own.
/// </remarks>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LearnedMessageNamesTests.cs</tests>
[TypeNameAuthority]
internal sealed class LearnedMessageNames {
  /// <summary>More names than any one service's messages are renamed to.</summary>
  public const int LIMIT = 1_000;

  /// <summary>What this process has learned.</summary>
  public static LearnedMessageNames Registered { get; } = new();

  /// <summary>The counter of names refused because there were too many already.</summary>
  public const string REFUSED = "whizbang.messages.learned_names_refused";

  private static readonly Meter _meter = new("Whizbang.LearnedMessageNames");
  private static readonly Counter<long> _refused = _meter.CreateCounter<long>(
    REFUSED, description: "Messages whose new name was not learned because the limit of learned names was reached; they are not recognized");

  private bool _isFullUnsaid;
  private readonly Lock _gate = new();
  private readonly ConcurrentDictionary<string, Learned> _types = new(StringComparer.Ordinal);

  // The message's stored name here, and its type; or the types that represent it, and no type of its own.
  private sealed record Learned(string Key, string CurrentName, Type? Type, IReadOnlyList<Type> StandIns);

  /// <summary>Whether none was learned, as in a process whose senders renamed nothing.</summary>
  public bool IsEmpty => _types.IsEmpty;

  /// <summary>Each learned name, with each type it can be read as: a copy, since another message can teach one meanwhile.</summary>
  public IReadOnlyCollection<KeyValuePair<string, Type>> GetAll() => [.. _types.ToArray()
    .SelectMany(static name => (name.Value.Type is { } type ? [type] : name.Value.StandIns).Select(type => KeyValuePair.Create(name.Key, type)))];

  /// <summary>
  /// Raised when a name was learned, on the thread that is receiving the message: what follows is only signaled here. Events lost
  /// under the name before are then asked for (<see cref="Workers.SubscriptionExpansionWorker"/>).
  /// </summary>
  public event Action? NewNameLearned;

  /// <summary>Whether the limit was reached and nobody said so yet: true once, for the worker that logs it.</summary>
  public bool TakeIsFull() => Volatile.Read(ref _isFullUnsaid) && Interlocked.Exchange(ref _isFullUnsaid, false);

  /// <summary>Learns <paramref name="storedName"/>, when <paramref name="contract"/> says it is a message this service has.</summary>
  /// <param name="storedName">The name as stored or sent.</param>
  /// <param name="contract">What the sender said of the message, or null when it said nothing.</param>
  /// <returns>True when the name was learned now.</returns>
  public bool Learn(string storedName, MessageContractStamp? contract) {
    ArgumentNullException.ThrowIfNull(storedName);
    if (contract?.Key is not { Length: > 0 } key || storedName.Length == 0 || JsonContextRegistry.TryGetTypeByName(storedName, out _)) {
      return false;
    }
    if ((_ofTheTypeOf(key, contract.Version) ?? _ofARepresentedMessage(storedName, key)) is not { } learned) {
      return false;
    }
    lock (_gate) {
      var name = EventTypeMatchingHelper.NormalizeTypeName(storedName);
      if (_types.ContainsKey(name)) {
        return false;
      }
      if (_types.Count >= LIMIT) {
        _refused.Add(1);
        return false;
      }
      _types[name] = learned;
      if (_types.Count == LIMIT) {
        Volatile.Write(ref _isFullUnsaid, true);
      }
    }
    NewNameLearned?.Invoke();
    return true;
  }

  /// <summary>Learns a name kept before (<see cref="IWorkCoordinator.GetLearnedMessageNamesAsync"/>), as the type it was read as then.</summary>
  /// <param name="kept">The kept name.</param>
  /// <returns>True when the name was learned now; false when this build has it, or has no type for its message any more.</returns>
  public bool Learn(LearnedMessageName kept) {
    ArgumentNullException.ThrowIfNull(kept);
    var version = JsonContextRegistry.TryGetTypeByName(kept.CurrentName, out var type) ? _versionOf(type) : int.MaxValue;
    return Learn(kept.Name, new MessageContractStamp { Key = kept.Key, Version = version });
  }

  private static Learned? _ofTheTypeOf(string key, int version) {
    var types = _typesOf(key);
    return types.Count == 0 ? null : _of(key, types.FirstOrDefault(type => _versionOf(type) == version) ?? types[0]);
  }

  private static Learned _of(string key, Type type) => new(key, TypeNameFormatter.Format(type), type, []);

  // A represented message is known here by its full name alone, which is its key unless its sender gave it another.
  private static Learned? _ofARepresentedMessage(string storedName, string key) =>
    MessageRepresentations.Registered.Of(storedName).Count == 0 && MessageRepresentations.Registered.Of(key) is { Count: > 0 } representations
      ? new(key, representations[0].Message, null, [.. representations.Select(static r => r.Type).Distinct()])
      : null;

  /// <summary>The type a learned name is read as.</summary>
  /// <param name="storedName">The name as stored or sent.</param>
  /// <param name="type">The type, when this returns true.</param>
  public bool TryGet(string storedName, [NotNullWhen(true)] out Type? type) {
    type = _find(storedName)?.Type;
    return type is not null;
  }

  /// <summary>The name a message is represented under here, for a name learned for it since.</summary>
  /// <param name="storedName">The name as stored or sent.</param>
  /// <returns>The name the representing types declare, or null when this isn't a learned name of a represented message.</returns>
  public string? RepresentedNameOf(string storedName) => _find(storedName) is { Type: null } found ? found.CurrentName : null;

  /// <summary>A learned name as a store keeps it, or null for any other.</summary>
  /// <param name="storedName">The name as stored or sent.</param>
  public LearnedMessageName? Find(string storedName) => _find(storedName) is { } found
    ? new(EventTypeMatchingHelper.NormalizeTypeName(storedName), found.Key, found.CurrentName)
    : null;

  private Learned? _find(string? storedName) =>
    !_types.IsEmpty && !string.IsNullOrEmpty(storedName) && _types.TryGetValue(EventTypeMatchingHelper.NormalizeTypeName(storedName), out var found) ? found : null;

  /// <summary>
  /// Whether a message says it is another message here than the one of its name. Two messages of this service swapped names in
  /// the sender's build: read by its name it would be the wrong one.
  /// </summary>
  /// <param name="storedName">The name as stored or sent.</param>
  /// <param name="contract">What the sender said of the message, or null when it said nothing.</param>
  public static bool IsAnothersName(string storedName, MessageContractStamp? contract) =>
    contract?.Key is { Length: > 0 } key
    && JsonContextRegistry.TryGetTypeByName(storedName, out var named)
    && _typesOf(key) is { Count: > 0 } types
    && !types.Contains(named);

  /// <summary>Why a message <see cref="IsAnothersName"/> is true for isn't handled here.</summary>
  /// <param name="storedName">The name as stored or sent.</param>
  /// <param name="contract">What the sender said of the message.</param>
  public static string RefusalOf(string storedName, MessageContractStamp contract) =>
    $"The message is named '{storedName}', which is another message here than the one it says it is ('{contract.Key}'). "
    + "The sender's build gave that name to it, and this one doesn't have the change yet";

  // The newest version first. A message nothing was declared for is version 1 of one named after its type.
  private static IReadOnlyList<Type> _typesOf(string key) {
    if (MessageContracts.Registered.TypesOf(key) is { Count: > 0 } declared) {
      return declared;
    }
    return StoredTypeResolver.TryResolveInAnyAssembly(key, out var type) && (MessageContracts.Registered.Of(type)?.Key ?? key) == key ? [type] : [];
  }

  private static int _versionOf(Type type) => MessageContracts.Registered.Of(type)?.Version ?? 1;
}
