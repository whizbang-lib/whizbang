// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// #2788: a perspective that never shows a stale order holds only if every path that writes its rows carries the cursor
/// fence. The paths are found by machine, never listed by hand: each SQL function whose latest definition writes a table
/// it names at run time (as every perspective table is named), and each type in the framework's storage assemblies that
/// implements a contract that writes perspective rows. Each must carry the fence or be named below with the reason it
/// does not need to.
/// </summary>
/// <remarks>
/// SQL comments are removed before the check, so a comment that names the fence never satisfies it. An exemption whose
/// path no longer writes, no longer exists, or now carries the fence fails the guard too, so the list cannot outlive what
/// it excuses.
/// </remarks>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/906_AStrictPerspectiveHoldsItsCursorOnEveryWriteAndRebuild.sql</code-under-test>
[Category("Migrations")]
[Category("Shard3")]
public partial class StrictOrderWritePathGuardTests {
  private static readonly string[] _sqlFence = ["__SCHEMA__.wh_hold_cursor_generation(", "__SCHEMA__.wh_held_cursor("];
  private const string CODE_FENCE = "CursorFence";

  /// <summary>The functions that write a table they name at run time without the fence, and why the guarantee holds.</summary>
  private static readonly Dictionary<string, string> _exemptFunctions = new(StringComparer.Ordinal) {
    ["_wh_archive_deleted_lives_statement"] = "the statement wh_archive_deleted_lives runs: it moves a perspective's deleted "
      + "records into their archive (#3063), never a live record: a removal from the table, never a fold",
    ["_wh_define_write_through_view"] = "defines the trigger that forwards a write made through a read model's view to its "
      + "table; the forwarded write is the fenced statement itself",
    ["_wh_dispose_archived_stream_rows"] = "moves the rows of a stream archived whole, which no worker writes",
    ["_wh_restore_archived_stream_rows"] = "puts back the rows of a stream archived whole before its cursor is restored, "
      + "so no worker writes them meanwhile",
    ["cascade_delete_perspective_rows"] = "removes the rows a stream group evicted: a removal, never a fold, so nothing is "
      + "shown out of order",
    ["reap_enrolled_perspective_rows"] = "removes rows past their time to live: a removal, never a fold",
    ["reap_perspective_row_caps"] = "removes rows past a scope's cap: a removal, never a fold",
    ["reap_unbounded_ledgers"] = "trims the framework's own ledgers, never a perspective table",
    ["wh_arm_physical_column"] = "copies a row's own document value into a new physical column; no event is applied",
    ["wh_convert_shared_vectors"] = "changes how a row's vectors are stored, not their values; no event is applied",
    ["wh_open_read_contract"] = "records a read model's contract; no event is applied to a row",
    ["wh_partition_convert"] = "moves a ledger's rows between its partitions, never a perspective table",
    ["wh_partition_maintain"] = "maintains a ledger's partitions, never a perspective table",
    ["wh_partition_partman"] = "configures a ledger's partition manager, never a perspective table",
    ["wh_perform_maintenance"] = "removes finished work, snapshots and expired rows: removals, never a fold",
    ["wh_purge_streams"] = "the operator's purge of whole streams: a removal of the row with its cursor, never a fold",
    ["wh_receptor_handled_sweep"] = "trims the receptor ledger, never a perspective table",
    ["wh_reclaim_shared_vectors"] = "removes shared vectors no row references, never a perspective row",
  };

  /// <summary>The framework types that write perspective rows without the fence in their own code, and why it holds.</summary>
  private static readonly Dictionary<string, string> _exemptTypes = new(StringComparer.Ordinal) {
    ["Whizbang.Data.EFCore.Postgres.EFCorePostgresPerspectiveWriteSink"] = "hands every write to PostgresPerspectiveWriter, "
      + "which binds each write's own cursor fence in the statement that writes it",
    ["Whizbang.Data.EFCore.Postgres.PostgresUpsertStrategy"] = "writes through BaseUpsertStrategy, which carries the fence",
    ["Whizbang.Data.EFCore.Postgres.InMemoryUpsertStrategy"] = "writes through BaseUpsertStrategy, which carries the fence; "
      + "the in-memory provider it serves has no cursors to hold",
    ["Whizbang.Data.EFCore.Postgres.Collective.EFCoreCollectiveEventExecutor`1"] = "a collective is written by predicate "
      + "over many rows; a strict perspective with one on its model is refused at build (WHIZ301) and at startup",
    ["Whizbang.Data.Dapper.Postgres.Collective.DapperCollectiveEventExecutor`1"] = "a collective is written by predicate "
      + "over many rows; a strict perspective with one on its model is refused at build (WHIZ301) and at startup",
    ["Whizbang.Data.Postgres.PostgresStreamPurger"] = "the operator's purge of whole streams (wh_purge_streams): a removal "
      + "of the row with its cursor, never a fold",
    ["Whizbang.Data.Postgres.Perspectives.PostgresPerspectiveTableSwapper"] = "a blue-green rebuild writes a shadow table "
      + "no worker writes, and catches it up with the live table closed to them",
  };

  /// <summary>The contracts whose implementations write perspective rows.</summary>
  private static readonly Type[] _rowWriters = [
    typeof(IPerspectiveWriteSink), typeof(IPerspectiveStore<>), typeof(IDbUpsertStrategy), typeof(ICollectiveEventExecutor),
    typeof(IPerspectiveTableSwapper), typeof(IStreamPurger),
  ];

  [GeneratedRegex(@"--[^\n]*")]
  private static partial Regex LineComment();

  // A write to a table the statement names at run time: how every write to a perspective table is made in SQL.
  [GeneratedRegex(@"(DELETE\s+FROM|UPDATE|INSERT\s+INTO)\s+%[IsL]", RegexOptions.IgnoreCase)]
  private static partial Regex WritesANamedTable();

  [Test]
  public async Task EveryFunctionThatWritesATableNamedAtRunTime_CarriesTheCursorFence_OrIsExemptWithAReasonAsync() {
    var latest = _latest(_migrations());
    var paths = _sqlPaths(latest);

    await Assert.That(latest.Count).IsGreaterThan(100)
      .Because("precondition: the scan read the migrations' functions, or it would pass by reading nothing");
    await Assert.That(paths).Contains("wh_purge_streams").Because("precondition: the shape finds a perspective-row write");
    await Assert.That(latest["wh_hold_cursor_generation"]).Contains("FOR SHARE")
      .Because("precondition: the fence this guard looks for is the one 906 defines");

    var offenders = _sqlOffenders(latest);

    await Assert.That(offenders).IsEmpty()
      .Because("a path that writes perspective rows without the fence lets a strict perspective show a stale order: "
        + string.Join("; ", offenders));
  }

  [Test]
  [RequiresUnreferencedCode("Enumerates the storage assemblies' types.")]
  public async Task EveryTypeThatWritesPerspectiveRows_CarriesTheCursorFence_OrIsExemptWithAReasonAsync() {
    var writers = _writerTypes();

    await Assert.That(writers.Keys).Contains("Whizbang.Data.EFCore.Postgres.EFCorePostgresPerspectiveWriteSink")
      .Because("precondition: the scan finds the set-based sink");
    await Assert.That(writers.Keys).Contains("Whizbang.Data.Dapper.Postgres.DapperPostgresPerspectiveStore`1");
    await Assert.That(writers.Keys).Contains("Whizbang.Data.EFCore.Postgres.BaseUpsertStrategy");
    var setBasedWriter = await File.ReadAllTextAsync(Path.Combine(
      _repositoryRoot(), "src", "Whizbang.Data.Postgres", "Perspectives", "PostgresPerspectiveWriter.cs"));
    await Assert.That(setBasedWriter).Contains(CODE_FENCE)
      .Because("the set-based sink's exemption rests on the writer it hands every write to carrying the fence");

    var offenders = _typeOffenders(writers.ToDictionary(w => w.Key, w => _sourceOf(w.Value), StringComparer.Ordinal));

    await Assert.That(offenders).IsEmpty()
      .Because("a type that writes perspective rows without the fence lets a strict perspective show a stale order: "
        + string.Join("; ", offenders));
  }

  [Test]
  public async Task TheGuard_FlagsAnUnfencedPath_AndAStaleExemption_AndPassesAFencedOneAsync() {
    var probe = _latest([
      ("001_a.sql", """
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_unfenced_write(t TEXT) RETURNS void AS $$
        BEGIN
          -- __SCHEMA__.wh_hold_cursor_generation( in a comment does not count
          EXECUTE format('UPDATE %I.%I SET data = data', 's', t);
        END;
        $$ LANGUAGE plpgsql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_fenced_write(t TEXT) RETURNS void AS $$
        BEGIN
          EXECUTE format('UPDATE %I.%I SET data = data WHERE __SCHEMA__.wh_hold_cursor_generation(id, $1, $2)', 's', t);
        END;
        $$ LANGUAGE plpgsql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_purge_streams() RETURNS void AS $$
        BEGIN
          PERFORM 1;
        END;
        $$ LANGUAGE plpgsql;
        """),
    ]);
    var sqlOffenders = _sqlOffenders(probe);
    var typeOffenders = _typeOffenders(new Dictionary<string, string>(StringComparer.Ordinal) {
      ["Probe.Unfenced"] = "public sealed class Unfenced { }",
      ["Probe.Fenced"] = "public sealed class Fenced { object? _ = write.CursorFence; }",
    });

    await Assert.That(sqlOffenders).Contains("wh_unfenced_write: writes a table named at run time without the cursor fence");
    await Assert.That(sqlOffenders).Contains("wh_purge_streams: exempt, but it no longer writes a table named at run time");
    await Assert.That(sqlOffenders.Any(o => o.StartsWith("wh_fenced_write", StringComparison.Ordinal))).IsFalse();
    await Assert.That(typeOffenders).Contains("Probe.Unfenced: writes perspective rows without the cursor fence");
    await Assert.That(typeOffenders.Any(o => o.StartsWith("Probe.Fenced", StringComparison.Ordinal))).IsFalse();
  }

  private static List<string> _sqlPaths(IReadOnlyDictionary<string, string> latest) =>
    [.. latest.Where(f => WritesANamedTable().IsMatch(f.Value)).Select(f => f.Key).Order(StringComparer.Ordinal)];

  private static List<string> _sqlOffenders(IReadOnlyDictionary<string, string> latest) {
    var paths = _sqlPaths(latest);
    var offenders = paths
      .Where(name => !_exemptFunctions.ContainsKey(name) && !_sqlFence.Any(fence => latest[name].Contains(fence, StringComparison.Ordinal)))
      .Select(name => $"{name}: writes a table named at run time without the cursor fence")
      .ToList();
    offenders.AddRange(_exemptFunctions.Keys
      .Where(name => !paths.Contains(name))
      .Select(name => $"{name}: exempt, but it no longer writes a table named at run time"));
    offenders.AddRange(_exemptFunctions.Keys
      .Where(name => paths.Contains(name) && _sqlFence.Any(fence => latest[name].Contains(fence, StringComparison.Ordinal)))
      .Select(name => $"{name}: exempt, but it carries the cursor fence now"));
    return offenders;
  }

  private static List<string> _typeOffenders(IReadOnlyDictionary<string, string> sourceByType) {
    var offenders = sourceByType
      .Where(t => !_exemptTypes.ContainsKey(t.Key) && !t.Value.Contains(CODE_FENCE, StringComparison.Ordinal))
      .Select(t => $"{t.Key}: writes perspective rows without the cursor fence")
      .ToList();
    offenders.AddRange(_exemptTypes.Keys
      .Where(name => !sourceByType.ContainsKey(name))
      .Select(name => $"{name}: exempt, but it no longer writes perspective rows"));
    offenders.AddRange(_exemptTypes.Keys
      .Where(name => sourceByType.TryGetValue(name, out var source) && source.Contains(CODE_FENCE, StringComparison.Ordinal))
      .Select(name => $"{name}: exempt, but it carries the cursor fence now"));
    return offenders;
  }

  /// <summary>Every class in the framework's storage assemblies that implements a row-writing contract.</summary>
  [RequiresUnreferencedCode("Enumerates the storage assemblies' types.")]
  private static Dictionary<string, Type> _writerTypes() {
    Assembly[] assemblies = [
      typeof(IPerspectiveWriteSink).Assembly, typeof(MigrationFunctionBodies).Assembly, typeof(IDbUpsertStrategy).Assembly,
      typeof(Whizbang.Data.Dapper.Postgres.DapperPerspectiveRebuildHolds).Assembly,
    ];
    return assemblies
      .SelectMany(static a => a.GetTypes())
      // An abstract base is included: it is where a family of writers keeps the code that writes.
      .Where(static t => t is { IsClass: true }
        && t.GetCustomAttribute<System.Runtime.CompilerServices.CompilerGeneratedAttribute>() is null
        && _rowWriters.Any(contract => _implements(t, contract)))
      .ToDictionary(static t => t.FullName!, static t => t, StringComparer.Ordinal);
  }

  private static bool _implements(Type type, Type contract) =>
    contract.IsGenericTypeDefinition
      ? type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == contract)
      : contract.IsAssignableFrom(type);

  /// <summary>The source of every file under <c>src</c> that declares <paramref name="type"/>.</summary>
  private static string _sourceOf(Type type) {
    var name = type.Name.Split('`')[0];
    var declaration = new Regex(@"\b(class|record|struct)\s+" + Regex.Escape(name) + @"\b");
    var directory = Path.Combine(_repositoryRoot(), "src", type.Assembly.GetName().Name!);
    var files = Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
      .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
      .Select(File.ReadAllText)
      .Where(text => declaration.IsMatch(text))
      .ToList();
    return files.Count == 0
      ? throw new InvalidOperationException($"no source under {directory} declares {type.FullName}, so the guard cannot read it")
      : string.Join("\n", files);
  }

  /// <summary>Each function's latest definition, comments removed before the whitespace is normalized.</summary>
  private static Dictionary<string, string> _latest(IEnumerable<(string Name, string Sql)> migrations) =>
    MigrationFunctionBodies.LastWord(migrations.Select(m => (m.Name, LineComment().Replace(m.Sql, ""))))
      .ToDictionary(f => f.Key, f => f.Value.NormalizedBody, StringComparer.Ordinal);

  private static IEnumerable<(string Name, string Sql)> _migrations() {
    var directory = Path.Combine(_repositoryRoot(), "src", "Whizbang.Data.Postgres", "Migrations");
    return Directory.EnumerateFiles(directory, "*.sql")
      .Where(f => !f.EndsWith(".down.sql", StringComparison.Ordinal))
      .Order(MigrationFileOrder.Instance)
      .Select(f => (Path.GetFileName(f), File.ReadAllText(f)));
  }

  /// <summary>The repository root, found by walking up to the directory holding <c>src</c> and <c>tests</c>.</summary>
  private static string _repositoryRoot() {
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null
        && !(Directory.Exists(Path.Combine(dir.FullName, "src"))
          && Directory.Exists(Path.Combine(dir.FullName, "tests")))) {
      dir = dir.Parent;
    }
    return dir?.FullName
      ?? throw new InvalidOperationException("could not find the repository root, so the guard cannot scan what it guards");
  }
}
