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

/// <summary>A presence ping: a type a service later declares ephemeral (#2206), after it stored a history of it.</summary>
public sealed record PresenceNoted(Guid ItemId, int Step);

/// <summary>How a scenario writes one of the contracts.</summary>
internal static class ConvergenceEmit {
  private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

  /// <summary>The stored (wire) type name of a contract, as the framework renders it.</summary>
  public static string TypeOf<T>() => TypeNameFormatter.Format(typeof(T));

  /// <summary>
  /// The assembly-qualified rendering an older build of the contracts wrote (a composite child id derived before #2266
  /// hashed it): the wire form with the build's version decoration.
  /// </summary>
  public static string OlderBuildOf<T>(int major, int minor) =>
    TypeOf<T>() + $", Version={major}.{minor}.0.0, Culture=neutral, PublicKeyToken=null";

  /// <summary>An emit of <paramref name="payload"/> on <paramref name="stream"/>, optionally under a given id.</summary>
  public static TwoServiceEmit Of<T>(Guid stream, T payload, Guid? id = null) =>
    new(stream, TypeOf<T>(), 0, null, JsonSerializer.Serialize(payload, _json), id);
}
