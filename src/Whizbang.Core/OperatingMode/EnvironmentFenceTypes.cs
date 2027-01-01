// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// Where an instance runs (#2712): the database host and name it is connected to, the broker namespace, and the
/// configured environment id. A restore copies the data, not the place, so a database whose recorded identity differs
/// from where it now runs is a restored or moved copy.
/// </summary>
/// <param name="DatabaseHost">The database server's host, lower-cased; null when there is no database.</param>
/// <param name="DatabaseName">The database name; null when there is no database.</param>
/// <param name="BrokerNamespace">The broker namespace's host name, lower-cased; null when there is no broker.</param>
/// <param name="EnvironmentId">The configured <c>Whizbang:EnvironmentId</c>; null when not set.</param>
/// <docs>operations/operating-mode/environment-fence</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/EnvironmentFenceTests.cs</tests>
public sealed record EnvironmentIdentity(string? DatabaseHost, string? DatabaseName, string? BrokerNamespace, string? EnvironmentId) {
  /// <summary>
  /// Whether this recorded identity names the same database as <paramref name="current"/>: the same host and database
  /// name (without regard to case), and the same environment id when this one recorded one.
  /// </summary>
  /// <param name="current">Where the instance runs now.</param>
  /// <returns>Whether the database is where it was bound.</returns>
  public bool SameDatabaseAs(EnvironmentIdentity current) {
    ArgumentNullException.ThrowIfNull(current);
    return string.Equals(DatabaseHost, current.DatabaseHost, StringComparison.OrdinalIgnoreCase)
      && string.Equals(DatabaseName, current.DatabaseName, StringComparison.OrdinalIgnoreCase)
      && (EnvironmentId is null || string.Equals(EnvironmentId, current.EnvironmentId, StringComparison.Ordinal));
  }
}

/// <summary>The binding the database records: who it belongs to and when it was bound.</summary>
/// <param name="BindingId">The random id the binding was given.</param>
/// <param name="Identity">The identity it was bound at.</param>
/// <param name="BoundAt">When.</param>
/// <param name="BoundBy">Who: the first instance, or the actor of a rebind.</param>
/// <docs>operations/operating-mode/environment-fence</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/EnvironmentFenceTests.cs</tests>
public sealed record EnvironmentBinding(Guid BindingId, EnvironmentIdentity Identity, DateTimeOffset BoundAt, string BoundBy);

/// <summary>The environment fence's verdict.</summary>
/// <docs>operations/operating-mode/environment-fence</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/EnvironmentFenceTests.cs</tests>
public enum EnvironmentFenceVerdict {
  /// <summary>The database had no binding; this instance bound it (and the broker, when the broker half runs).</summary>
  Bound = 0,

  /// <summary>The database and the broker are where they were bound.</summary>
  Match = 1,

  /// <summary>The database's recorded identity differs from where it runs: a restored or moved copy.</summary>
  RestoredCopy = 2,

  /// <summary>The broker carries another binding's marker: another environment owns it.</summary>
  ForeignBroker = 3,
}

/// <summary>What the broker's marker said.</summary>
/// <docs>operations/operating-mode/environment-fence</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/EnvironmentFenceTests.cs</tests>
public enum BrokerMarkerCheck {
  /// <summary>The broker has no marker (and none was written).</summary>
  Absent = 0,

  /// <summary>The broker carries this binding's marker.</summary>
  Matches = 1,

  /// <summary>The broker had no marker and this binding's was written.</summary>
  Claimed = 2,

  /// <summary>The broker carries another binding's marker.</summary>
  Foreign = 3,

  /// <summary>The marker could not be read (no management rights, or the broker cannot carry one).</summary>
  Unverifiable = 4,
}

/// <summary>The fence's result.</summary>
/// <param name="Verdict">The verdict.</param>
/// <param name="BrokerFenced">Whether the broker is bound to this environment (or has no marker to check: in-process).</param>
/// <param name="Recorded">The binding the database records (after binding, when it was unbound).</param>
/// <param name="Current">Where the instance runs now.</param>
/// <param name="Broker">What the broker's marker said; null when the broker half did not run.</param>
/// <param name="Provisional">A restored copy's own provisional binding, when it has one on a broker of its own.</param>
/// <docs>operations/operating-mode/environment-fence#decision-table</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/EnvironmentFenceTests.cs</tests>
public sealed record EnvironmentFenceResult(
    EnvironmentFenceVerdict Verdict, bool BrokerFenced, EnvironmentBinding Recorded, EnvironmentIdentity Current, BrokerMarkerCheck? Broker,
    EnvironmentBinding? Provisional = null) {
  /// <summary>
  /// The binding this copy acts under: the recorded binding in its own place, a restored copy's provisional binding, or
  /// null for a restored copy without one (whose runtime requests are not persisted as a source).
  /// </summary>
  public Guid? ActiveBindingId => Verdict == EnvironmentFenceVerdict.RestoredCopy ? Provisional?.BindingId : Recorded.BindingId;

  /// <summary>Whether the verdict forces at least Isolated.</summary>
  public bool Isolates => Verdict is EnvironmentFenceVerdict.RestoredCopy or EnvironmentFenceVerdict.ForeignBroker;
}

/// <summary>
/// The database half of the fence: where the binding is recorded and where the database runs now. The Postgres
/// drivers register one; without one the fence does not run.
/// </summary>
/// <docs>operations/operating-mode/environment-fence</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/EnvironmentFenceTests.cs</tests>
public interface IEnvironmentBindingStore {
  /// <summary>The database's host and name as this instance is connected to it.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The host (lower-cased) and the database name.</returns>
  Task<(string Host, string Database)> CurrentDatabaseAsync(CancellationToken cancellationToken);

  /// <summary>The recorded binding, or null when the database has none.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The binding, or null.</returns>
  Task<EnvironmentBinding?> ReadBindingAsync(CancellationToken cancellationToken);

  /// <summary>
  /// Records <paramref name="binding"/> when the database has none, and returns the binding the database holds
  /// afterward: <paramref name="binding"/>, or another instance's that won the race.
  /// </summary>
  /// <param name="binding">The binding to record.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The binding the database holds.</returns>
  Task<EnvironmentBinding> BindAsync(EnvironmentBinding binding, CancellationToken cancellationToken);

  /// <summary>
  /// A restored copy's provisional binding for <paramref name="current"/>, or null when it has none. It is recorded
  /// beside the restored binding, never in its place, so the copy stays a restored copy until it is rebound.
  /// </summary>
  /// <param name="current">Where the copy runs.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The provisional binding, or null.</returns>
  Task<EnvironmentBinding?> ReadProvisionalAsync(EnvironmentIdentity current, CancellationToken cancellationToken);

  /// <summary>
  /// Records <paramref name="provisional"/> when the copy has no provisional binding for its place, and returns the one
  /// it holds afterward.
  /// </summary>
  /// <param name="provisional">The provisional binding.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The provisional binding the database holds.</returns>
  Task<EnvironmentBinding> RecordProvisionalAsync(EnvironmentBinding provisional, CancellationToken cancellationToken);

  /// <summary>
  /// Replaces the recorded binding with <paramref name="binding"/>, drops every provisional binding, and appends an
  /// audit row: a rebind, or a recorded identity adopting an environment id it did not have.
  /// </summary>
  /// <param name="binding">The new binding.</param>
  /// <param name="reason">Why.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the binding is replaced.</returns>
  Task RebindAsync(EnvironmentBinding binding, string reason, CancellationToken cancellationToken);
}

/// <summary>
/// The broker half of the fence: a Whizbang-owned marker on the broker that names the binding it belongs to. Each
/// transport registers one; an in-process transport registers none.
/// </summary>
/// <docs>operations/operating-mode/environment-fence</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/EnvironmentFenceTests.cs</tests>
public interface IEnvironmentBrokerMarker {
  /// <summary>The broker namespace's host name, lower-cased.</summary>
  string BrokerNamespace { get; }

  /// <summary>
  /// Compares the broker's marker with <paramref name="bindingId"/>, writing it when the broker has none and
  /// <paramref name="claimIfAbsent"/> is set.
  /// </summary>
  /// <param name="bindingId">This environment's binding id.</param>
  /// <param name="claimIfAbsent">Whether to write the marker when the broker has none (never for a restored copy).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the marker said.</returns>
  Task<BrokerMarkerCheck> CheckAsync(Guid bindingId, bool claimIfAbsent, CancellationToken cancellationToken);

  /// <summary>Writes <paramref name="bindingId"/> as the broker's marker, replacing any marker: a rebind.</summary>
  /// <param name="bindingId">The binding id.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the marker is written.</returns>
  Task WriteAsync(Guid bindingId, CancellationToken cancellationToken);
}

/// <summary>The fence refused the start (<see cref="RestoreResponse.RefuseStart"/>).</summary>
/// <docs>operations/operating-mode/environment-fence</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/EnvironmentFenceTests.cs:Fence_OnRestoreDetected_RefuseStart_FailsResolution_AndKeepsMessagingHeldAsync</tests>
public sealed class EnvironmentFenceException : Exception {
  /// <summary>Creates the exception.</summary>
  public EnvironmentFenceException() : base("The environment fence refused the start.") { }

  /// <summary>Creates the exception.</summary>
  /// <param name="message">What the fence found.</param>
  public EnvironmentFenceException(string message) : base(message) { }

  /// <summary>Creates the exception.</summary>
  /// <param name="message">What the fence found.</param>
  /// <param name="innerException">The cause.</param>
  public EnvironmentFenceException(string message, Exception innerException) : base(message, innerException) { }

  /// <summary>Creates the exception from the fence's result.</summary>
  /// <param name="result">The fence's result.</param>
  public EnvironmentFenceException(EnvironmentFenceResult result) : base(OperatingModeDiagnostics.Describe(result)) {
    Result = result;
  }

  /// <summary>The fence's result, when it is the cause.</summary>
  public EnvironmentFenceResult? Result { get; }
}
