// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Whizbang.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

// The events the convergence scenarios and era fixtures write (#3010). Real types, so every stored type name comes from the
// framework's own rendering (TypeNameFormatter) and every payload from serializing an instance: no hand-written JSON and no
// hand-written type name stands in for what a service writes.

/// <summary>A short-lived item stream begins: the creating event of a saga item.</summary>
public sealed record ItemStarted(Guid ItemId, int Step);

/// <summary>A short-lived item stream ends.</summary>
public sealed record ItemCompleted(Guid ItemId, int Step);

/// <summary>An entry appended to a long-lived stream, as a conversation or a profile accumulates them.</summary>
public sealed record EntryAppended(Guid EntryId, int Sequence);

/// <summary>A child of a composite emitted by a workflow step: one of several events derived from one command.</summary>
public sealed record StepRecorded(Guid StepId, int Ordinal);

/// <summary>
/// A child of a composite carrying fields its producer stamps when it stores the event (#3242): the account, the service
/// that sent it and when it was sent. A receiver that derived the child from the composite as published rendered these
/// itself, so its copy's body can differ from the producer's stored body in exactly these fields.
/// </summary>
public sealed record StepStamped(Guid StepId, int Ordinal, Guid? AccountId, string OriginatingService, DateTimeOffset SentAt);

/// <summary>A presence ping: a type a service later declares ephemeral (#2206), after it stored a history of it.</summary>
public sealed record PresenceNoted(Guid ItemId, int Step);

/// <summary>
/// #3236: a latest-wins setting of an item, keyed by its name: a type declared superseding after a history of it was stored
/// and sealed. It sits in the origin's owned domain, so the origin reports it and the consumer's audit compares it.
/// </summary>
[Whizbang.Core.Attributes.Superseding]
public sealed record ItemSettingChanged : IEvent {
  /// <summary>The item, which is the stream.</summary>
  [StreamId]
  public Guid ItemId { get; init; }

  /// <summary>The setting's name, which is the key.</summary>
  [Whizbang.Core.Attributes.SupersedingKey]
  public string Name { get; init; } = "";

  /// <summary>The setting's value.</summary>
  public string Value { get; init; } = "";
}

/// <summary>An entry whose type was renamed after a history of it was stored: older events keep the name they were stored under.</summary>
public sealed record EntryRenamed : IEvent {
  /// <summary>The entry, which is the stream.</summary>
  [StreamId]
  public Guid EntryId { get; init; }

  /// <summary>Where the entry falls in its stream.</summary>
  public int Sequence { get; init; }
}

/// <summary>
/// <see cref="EntryRenamed"/> as the origin calls it since. No event here, so that nothing knows the name until a scenario deploys
/// it; each scenario has one of its own, because a process knows a name from then on.
/// </summary>
public sealed record EntryFiled;

/// <summary>The same, for the scenario that asks before it is deployed.</summary>
public sealed record EntryFiledWhileBehind;

/// <summary>How a scenario writes one of the contracts.</summary>
internal static class ConvergenceEmit {
  private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

  // #3242: a receiver's own rendering of a child leaves out a field it had no value for, as a deployed receiver's copy did.
  private static readonly JsonSerializerOptions _receiverJson = new(JsonSerializerDefaults.Web) {
    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
  };

  /// <summary>The stored (wire) type name of a contract, as the framework renders it.</summary>
  public static string TypeOf<T>() => TypeNameFormatter.Format(typeof(T));

  /// <summary>
  /// The assembly-qualified rendering an older build of the contracts wrote (a composite child id derived before #2266
  /// hashed it): the wire form with the build's version decoration.
  /// </summary>
  public static string OlderBuildOf<T>(int major, int minor) =>
    TypeOf<T>() + $", Version={major}.{minor}.0.0, Culture=neutral, PublicKeyToken=null";

  /// <summary>
  /// The body a receiver stored for <paramref name="payload"/> when it derived the event itself (#3242): serialized as the
  /// framework serializes it, except that a field with no value is left out rather than written as null.
  /// </summary>
  public static string ReceiverRenderingOf<T>(T payload) => JsonSerializer.Serialize(payload, _receiverJson);

  /// <summary>An emit of <paramref name="payload"/> on <paramref name="stream"/>, optionally under a given id.</summary>
  public static TwoServiceEmit Of<T>(Guid stream, T payload, Guid? id = null) =>
    new(stream, TypeOf<T>(), 0, null, JsonSerializer.Serialize(payload, _json), id);
}
