// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Text.Json;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Which form this process writes a strongly-typed id in inside a perspective document: the object
/// <c>{"Value": ...}</c> every release reads, or the UUID string a release from #2518 on reads (#2518).
/// </summary>
/// <remarks>
/// <para>
/// A release before #2518 maps an id in a document as a complex type, so its Entity Framework reader throws on a UUID
/// string. The UUID string is therefore written only once every live instance reads it: each instance announces that it
/// does (strong-id document level 1, <see cref="Whizbang.Core.Messaging.HeartbeatRequest.STRONG_ID_DOCUMENT_LEVEL"/>), and a schema's
/// gate latches once every live instance in it has. Until then this process writes the object form.
/// </para>
/// <para>
/// Each database schema the process writes documents to is held at startup until its gate is seen open
/// (<see cref="Hold"/>, <see cref="Open"/>), and the form is decided per schema: a write that names the schema it targets
/// (<see cref="WritingTo"/>, <see cref="WritesUuidStringTo"/>) writes the UUID string once that schema's gate is open,
/// whatever the process's other schemas say. A write that names none writes the UUID string only once at least one schema
/// is known and every one it knows is open, and never before: a process that has not started a schema writes the object
/// form. The latch is one-way, so a schema once open stays open for the life of the process. A schema with no gate at
/// all (its registry or the gate function is missing: not yet migrated, or migrated by an earlier release) is held like
/// any other, so nothing writes the UUID string into it; the gate is asked again each maintenance cycle.
/// </para>
/// <para>
/// Only the gate moves the process's form: the members that set it are internal, so consumer code cannot write the UUID
/// string ahead of the fleet. <c>StrongIdDocumentGate</c> in Whizbang.Data.Postgres is the public way in.
/// </para>
/// <para>
/// The process says which form it writes in its heartbeat, so the stored-form rewrite starts only once no live instance
/// can still write the object form (<see cref="Whizbang.Core.Messaging.HeartbeatRequest.STRONG_ID_DOCUMENT_FORM_KEY"/>).
/// </para>
/// </remarks>
/// <docs>fundamentals/identity/whizbang-ids#stored-form</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/WhizbangIdDocumentFormTests.cs</tests>
public static class WhizbangIdDocumentForm {
  private static readonly WhizbangIdDocumentFormState _process = new();
  private static readonly AsyncLocal<bool?> _scoped = new();
  private static readonly AsyncLocal<string[]?> _target = new();

  /// <summary>
  /// Whether a document written here stores a strongly-typed id as its UUID string: the scoped choice when one is set
  /// (<see cref="ScopeTo"/>); otherwise, inside <see cref="WritingTo"/>, whether that schema's gate is open; otherwise the
  /// process's (<see cref="ProcessWritesUuidString"/>).
  /// </summary>
  /// <remarks>Read once for every id a document write serializes, so it allocates nothing.</remarks>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/WhizbangIdDocumentFormTests.cs:ReadingTheForm_AllocatesNothing_WhateverTheScopeAsync</tests>
  public static bool WritesUuidString =>
    _scoped.Value ?? (_target.Value is { } keys ? _allOpen(keys) : _process.WritesUuidString);

  /// <summary>Whether every targeted schema's gate is open; a loop, not a delegate, so the read allocates nothing.</summary>
  private static bool _allOpen(string[] keys) {
    // S3267: All(...) would take a delegate, an allocation on every id a document write serializes (#2518).
#pragma warning disable S3267
    foreach (var key in keys) {
      if (!_process.IsOpen(key)) {
        return false;
      }
    }
#pragma warning restore S3267
    return true;
  }

  /// <summary>
  /// Whether a document written to a database schema stores a strongly-typed id as its UUID string: the scoped choice
  /// when one is set (<see cref="ScopeTo"/>), otherwise whether that schema's gate is open. A schema this process has not
  /// asked about is written in the object form.
  /// </summary>
  /// <param name="database">The database the schema is in.</param>
  /// <param name="schema">The schema; null or empty is <c>public</c>.</param>
  /// <returns>True to write the UUID string.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/WhizbangIdDocumentFormTests.cs:AWriteToAnOpenSchema_WritesTheUuidString_WhileAnotherIsHeldAsync</tests>
  public static bool WritesUuidStringTo(string? database, string? schema) =>
    _scoped.Value ?? _process.IsOpen(database, schema);

  /// <summary>
  /// Names the database schema every document written in the current asynchronous flow targets, until the returned scope
  /// is disposed, so <see cref="WritesUuidString"/> follows that schema's gate rather than the process's. It never writes
  /// the UUID string into a schema whose gate is not open.
  /// </summary>
  /// <param name="database">The database the schema is in.</param>
  /// <param name="schema">The schema; null or empty is <c>public</c>.</param>
  /// <returns>The scope; disposing it restores the target before.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/WhizbangIdDocumentFormTests.cs:AWriteToAnOpenSchema_WritesTheUuidString_WhileAnotherIsHeldAsync</tests>
  public static IDisposable WritingTo(string? database, string? schema) => WritingTo(database, [schema]);

  /// <summary>
  /// Names every database schema one write targets (a save that writes rows of several tables, for example), so
  /// <see cref="WritesUuidString"/> writes the UUID string only while every one of their gates is open, and the object
  /// form every release reads otherwise.
  /// </summary>
  /// <param name="database">The database the schemas are in.</param>
  /// <param name="schemas">The schemas; a null or empty one is <c>public</c>. None writes the object form.</param>
  /// <returns>The scope; disposing it restores the target before.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/WhizbangIdDocumentFormTests.cs:AWriteToSeveralSchemas_WritesTheUuidString_OnlyWhileEveryOneIsOpenAsync</tests>
  public static IDisposable WritingTo(string? database, IEnumerable<string?> schemas) {
    ArgumentNullException.ThrowIfNull(schemas);
    var previous = _target.Value;
    string[] keys = [.. schemas.Select(schema => WhizbangIdDocumentFormState.Key(database, schema)).Distinct(StringComparer.Ordinal)];
    _target.Value = keys.Length == 0 ? [WhizbangIdDocumentFormState.NONE] : keys;
    return new TargetScope(previous);
  }

  /// <summary>
  /// Whether serializer options write every registered strongly-typed id as its UUID string: what a store that serializes
  /// documents with them writes, whatever the gate says (the Dapper store). Options without Whizbang's converters write the
  /// object <c>{"Value": ...}</c>. An id type the options cannot serialize is not asked, since no document written with them
  /// holds one; with no id type registered, nothing is written either way, and this is true.
  /// </summary>
  /// <param name="options">The serializer options the store writes documents with.</param>
  /// <returns>True when every registered id the options serialize comes out as a JSON string.</returns>
  /// <tests>tests/Whizbang.Core.Tests/WhizbangIdJsonConverterReadTests.cs:WritesUuidStringWith_TellsWhizbangsOptionsFromAnApplicationsOwnAsync</tests>
  public static bool WritesUuidStringWith(JsonSerializerOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    var value = TrackedGuid.New().Value;
    foreach (var (idType, fromGuid) in WhizbangIdProviderRegistry.GetGuidConversions()) {
      // An id whose rule refuses a version 7 UUID is not built here; every generated id has the same converter, so the
      // others answer for it.
      if (!WhizbangIdProviderRegistry.AcceptsStreamId(idType, value) || !options.TryGetTypeInfo(idType, out var typeInfo)) {
        continue;
      }
      if (!JsonSerializer.Serialize(fromGuid(value), typeInfo).StartsWith('"')) {
        return false;
      }
    }
    return true;
  }

  /// <summary>
  /// Whether this process writes the UUID string: at least one schema is known, and every schema known is open.
  /// </summary>
  public static bool ProcessWritesUuidString => _process.WritesUuidString;

  /// <summary>
  /// Records a schema whose gate is not known to be open, so the process keeps writing the object form until it is.
  /// A schema already open stays open.
  /// </summary>
  /// <param name="database">The database the schema is in.</param>
  /// <param name="schema">The schema; null or empty is <c>public</c>.</param>
  internal static void Hold(string? database, string? schema) => _process.Hold(database, schema);

  /// <summary>Records that a schema's gate is open: every live instance in it reads the UUID string.</summary>
  /// <param name="database">The database the schema is in.</param>
  /// <param name="schema">The schema; null or empty is <c>public</c>.</param>
  internal static void Open(string? database, string? schema) => _process.Open(database, schema);

  /// <inheritdoc cref="WhizbangIdDocumentFormState.Rename"/>
  internal static void Rename(string provisional, string database) => _process.Rename(provisional, database);

  /// <summary>Whether this process has seen the gate of a database schema open.</summary>
  /// <param name="database">The database the schema is in.</param>
  /// <param name="schema">The schema; null or empty is <c>public</c>.</param>
  /// <returns>True once its gate was seen open; false while held or never seen.</returns>
  internal static bool IsOpen(string? database, string? schema) => _process.IsOpen(database, schema);

  /// <summary>Whether this process holds a database schema: known, and its gate not seen open.</summary>
  /// <param name="database">The database the schema is in.</param>
  /// <param name="schema">The schema; null or empty is <c>public</c>.</param>
  /// <returns>True while held.</returns>
  internal static bool IsHeld(string? database, string? schema) => _process.IsHeld(database, schema);

  /// <summary>
  /// Sets the form for the current asynchronous flow, until the returned scope is disposed, whatever the process writes:
  /// for tests.
  /// </summary>
  /// <param name="uuidString">Whether to write the UUID string.</param>
  /// <returns>The scope; disposing it restores the form before.</returns>
  internal static IDisposable ScopeTo(bool uuidString) {
    var previous = _scoped.Value;
    _scoped.Value = uuidString;
    return new Scope(previous);
  }

  private sealed class Scope(bool? previous) : IDisposable {
    public void Dispose() => _scoped.Value = previous;
  }

  private sealed class TargetScope(string[]? previous) : IDisposable {
    public void Dispose() => _target.Value = previous;
  }
}

/// <summary>The database schemas one process writes documents to, and whether each one's gate is open (#2518).</summary>
/// <remarks>
/// Read on every strongly-typed id a document write serializes, from every perspective worker, so a read never locks: the
/// schemas are an immutable snapshot, replaced whole under <see cref="_gate"/> by the rare writer (a gate check, once per
/// schema per maintenance cycle).
/// </remarks>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/WhizbangIdDocumentFormTests.cs</tests>
internal sealed class WhizbangIdDocumentFormState {
  /// <summary>The schema name a null or empty one stands for.</summary>
  private const string DEFAULT_SCHEMA = "public";

  /// <summary>The key of a write that targets no schema: never open.</summary>
  internal const string NONE = "";

  private readonly Lock _gate = new();
  private volatile Snapshot _snapshot = new(ImmutableDictionary<string, bool>.Empty.WithComparers(StringComparer.Ordinal), false);

  /// <summary>At least one schema is known, and every schema known is open.</summary>
  public bool WritesUuidString => _snapshot.WritesUuidString;

  /// <summary>Records a schema not known to be open; one already open stays open.</summary>
  /// <param name="database">The database the schema is in.</param>
  /// <param name="schema">The schema; null or empty is <c>public</c>.</param>
  public void Hold(string? database, string? schema) => _change(schemas => _held(schemas, Key(database, schema)));

  /// <summary>Records that a schema is open.</summary>
  /// <param name="database">The database the schema is in.</param>
  /// <param name="schema">The schema; null or empty is <c>public</c>.</param>
  public void Open(string? database, string? schema) => _change(schemas => schemas.SetItem(Key(database, schema), true));

  /// <summary>
  /// Moves every schema held under a name a database was known by before the server named it to the server's name, so a
  /// hold recorded while the database could not be asked keeps holding the schema it meant. A schema already known under
  /// the server's name keeps its state.
  /// </summary>
  /// <param name="provisional">The name the schemas were held under.</param>
  /// <param name="database">The name the server reports.</param>
  public void Rename(string provisional, string database) {
    var prefix = provisional + "/";
    _change(schemas => {
      foreach (var key in schemas.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList()) {
        schemas = _held(schemas.Remove(key), database + "/" + key[prefix.Length..]);
      }
      return schemas;
    });
  }

  /// <summary>Whether a schema is known and not open.</summary>
  /// <param name="database">The database the schema is in.</param>
  /// <param name="schema">The schema; null or empty is <c>public</c>.</param>
  /// <returns>True while held.</returns>
  public bool IsHeld(string? database, string? schema) =>
    _snapshot.Schemas.TryGetValue(Key(database, schema), out var open) && !open;

  /// <summary>Whether a schema is known and open.</summary>
  /// <param name="database">The database the schema is in.</param>
  /// <param name="schema">The schema; null or empty is <c>public</c>.</param>
  /// <returns>True once open.</returns>
  public bool IsOpen(string? database, string? schema) => IsOpen(Key(database, schema));

  /// <summary>Whether a schema is known and open, by its <see cref="Key"/>.</summary>
  /// <param name="key">The schema's key.</param>
  /// <returns>True once open.</returns>
  public bool IsOpen(string key) => _snapshot.Schemas.TryGetValue(key, out var open) && open;

  /// <summary>The key a database schema is known by.</summary>
  /// <param name="database">The database the schema is in.</param>
  /// <param name="schema">The schema; null or empty is <c>public</c>.</param>
  /// <returns>The key.</returns>
  public static string Key(string? database, string? schema) =>
    (database ?? string.Empty) + "/" + (string.IsNullOrEmpty(schema) ? DEFAULT_SCHEMA : schema);

  private static ImmutableDictionary<string, bool> _held(ImmutableDictionary<string, bool> schemas, string key) =>
    schemas.ContainsKey(key) ? schemas : schemas.Add(key, false);

  private void _change(Func<ImmutableDictionary<string, bool>, ImmutableDictionary<string, bool>> change) {
    lock (_gate) {
      var schemas = change(_snapshot.Schemas);
      _snapshot = new Snapshot(schemas, !schemas.IsEmpty && schemas.Values.All(open => open));
    }
  }

  private sealed record Snapshot(ImmutableDictionary<string, bool> Schemas, bool WritesUuidString);
}
