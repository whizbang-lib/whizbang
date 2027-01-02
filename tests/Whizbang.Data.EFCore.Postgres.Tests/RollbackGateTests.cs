// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Startup;
using Whizbang.Core.Versioning;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Data.Postgres;
using Whizbang.Tests.PostgresDiagnostics;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2022, owner decision 3: the rollback gate. An instance may serve a database a newer version has touched only when
/// nothing was applied after its own version: no W! migration applied by a newer library, and no application schema
/// change (a perspective table, an association) applied by a newer application or library. A migration cannot be
/// reversed yet (#2122), so anything applied since stands the instance down with an error naming each change and who
/// applied it. A schema pass that applied nothing (it only re-stamped the ledger) leaves nothing to fear: an application
/// rolled back with nothing migrated since serves normally.
/// </summary>
/// <remarks>
/// Who applied a change is <c>wh_schema_migrations.applied_version_id</c> (359), kept by a trigger: set when a row is
/// inserted or its content hash changes, kept through skips and re-stamps, never moved by a failure. The ledger rows are
/// written here as a pass writes them, so the trigger decides what each write applied.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/359_TheLedgerRecordsWhoAppliedEachChange.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresStartupAssessment.cs</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class RollbackGateTests : EFCoreTestBase {
  /// <summary>The limit on one test of the gate against a database: a hang guard, never the judge of an outcome.</summary>
  /// <remarks>
  /// A test here is a handful of statements and one assessment, every one a read or a one-row write with no lock to wait
  /// for, each bounded by the driver's own command timeout, so a statement that hangs fails by name. Alone a test takes
  /// about a second; on a build server short of disk (#3403) one took past the old limit of a minute and failed with no
  /// sign of where. The limit stays far past that, and what the test's sessions were doing while it ran is in its output
  /// (<see cref="PostgresWaitReport"/>), as is each step it reached.
  /// </remarks>
  private const int HANG_GUARD_MILLISECONDS = 300_000;

  private const string SINCE = "schema change(s) were applied by a newer version that this version did not make, and 1 cannot be "
    + "reversed";

  private PostgresWaitReport? _waits;

  /// <summary>Starts the test's wait report, after the base class has made the test's database.</summary>
  [Before(Test)]
  public void StartWaitReport() => _waits = PostgresWaitReport.Start(ConnectionString, TestContext.Current);

  /// <summary>Ends the wait report, before the base class drops the test's database.</summary>
  [After(Test)]
  public async Task StopWaitReportAsync() {
    if (_waits is not null) {
      await _waits.DisposeAsync();
    }
  }

  private EFCorePostgresStartupAssessor _assessor(string library, string? application, bool overrideIncompatibility = false) {
    var services = new ServiceCollection();
    services.AddScoped(_ => CreateDbContext());
    return new EFCorePostgresStartupAssessor(
      services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), typeof(WorkCoordinationDbContext),
      new LibraryVersionProvider(library), new ApplicationVersionProvider(ApplicationVersion.FromRecorded(application)),
      overrides: SchemaGateOverrides.Both(overrideIncompatibility, allowLossyRollback: false));
  }

  private async Task<T> _scalarAsync<T>(string sql, CancellationToken ct, params (string Name, object Value)[] args) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(ct);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in args) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return (T)(await cmd.ExecuteScalarAsync(ct))!;
  }

  private async Task _execAsync(string sql, CancellationToken ct, params (string Name, object Value)[] args) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(ct);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in args) {
      cmd.Parameters.AddWithValue(name, value);
    }
    await cmd.ExecuteNonQueryAsync(ct);
  }

  /// <summary>The library version this test database's ledger was written at: the version of this build.</summary>
  private Task<string> _ledgerLibraryAsync(CancellationToken ct) => _scalarAsync<string>("""
    SELECT v.library_version FROM wh_schema_migrations m JOIN wh_schema_versions v ON v.id = m.applied_version_id
    WHERE m.owner = 'whizbang' ORDER BY m.file_name DESC LIMIT 1
    """, ct);

  private Task<int> _versionAsync(string library, string application, CancellationToken ct) => _scalarAsync<int>("""
    INSERT INTO wh_schema_versions (library_version, application_version) VALUES (@library, @application)
    ON CONFLICT (library_version, application_version) DO UPDATE SET notes = wh_schema_versions.notes
    RETURNING id
    """, ct, ("library", library), ("application", application));

  /// <summary>A pass by <paramref name="versionId"/> that applied nothing: every row skipped and re-stamped.</summary>
  private Task _restampAsync(int versionId, CancellationToken ct) => _execAsync(
    "UPDATE wh_schema_migrations SET version_id = @v, status = 3, status_description = 'Skipped (hash unchanged)'", ct, ("v", versionId));

  /// <summary>A pass by <paramref name="versionId"/> that changed one row's content: it applied that change.</summary>
  private Task _applyAsync(string fileName, int versionId, CancellationToken ct) => _execAsync(
    "UPDATE wh_schema_migrations SET version_id = @v, content_hash = 'applied-by-a-newer-version', status = 2 WHERE file_name = @f",
    ct, ("v", versionId), ("f", fileName));

  private Task<string> _lastWhizbangMigrationAsync(CancellationToken ct) =>
    _scalarAsync<string>("SELECT max(file_name) FROM wh_schema_migrations WHERE owner = 'whizbang'", ct);

  // ── the record ─────────────────────────────────────────────────────

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task TheLedger_RecordsWhoAppliedAChange_AndKeepsItThroughSkipsAndFailuresAsync(CancellationToken ct) {
    var first = await _versionAsync("1.0.0", "1.0.0", ct);
    var second = await _versionAsync("2.0.0", "1.0.0", ct);
    var third = await _versionAsync("3.0.0", "1.0.0", ct);
    async Task<int?> appliedAsync() => await _scalarAsync<object>(
      "SELECT applied_version_id FROM wh_schema_migrations WHERE file_name = 'gate:probe'", ct) as int?;

    await _execAsync("INSERT INTO wh_schema_migrations (file_name, content_hash, version_id, status, owner) VALUES ('gate:probe', 'a', @v, 1, 'whizbang')",
      ct, ("v", first));
    await Assert.That(await appliedAsync()).IsEqualTo(first).Because("an insert is an apply");

    await _execAsync("UPDATE wh_schema_migrations SET version_id = @v, status = 3 WHERE file_name = 'gate:probe'", ct, ("v", second));
    await Assert.That(await appliedAsync()).IsEqualTo(first).Because("a skip re-stamps version_id and applies nothing");

    await _execAsync("UPDATE wh_schema_migrations SET version_id = @v, content_hash = 'b', status = -1 WHERE file_name = 'gate:probe'", ct, ("v", third));
    await Assert.That(await appliedAsync()).IsEqualTo(first).Because("a failed step rolled back: it applied nothing");

    await _execAsync("UPDATE wh_schema_migrations SET version_id = @v, content_hash = 'c', status = 2 WHERE file_name = 'gate:probe'", ct, ("v", third));
    await Assert.That(await appliedAsync()).IsEqualTo(third).Because("a content change is an apply");

    await _execAsync("INSERT INTO wh_schema_migrations (file_name, content_hash, version_id, status, owner) VALUES ('gate:failed', 'p', @v, -1, 'whizbang')",
      ct, ("v", third));
    await Assert.That(await _scalarAsync<object>("SELECT applied_version_id FROM wh_schema_migrations WHERE file_name = 'gate:failed'", ct))
      .IsEqualTo(DBNull.Value).Because("a row a failure inserted records nothing applied");
  }

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task ARowLastAppliedBeforeTheRecord_IsTakenAsAppliedByItsVersion_ThroughLaterSkipsAsync(CancellationToken ct) {
    // 359 rewrites no ledger row: a row whose last write before it was an apply (status 1, 2 or 4) names its applier in
    // version_id, and the first later write carries that over. A row last skipped names nobody.
    var first = await _versionAsync("1.0.0", "1.0.0", ct);
    var second = await _versionAsync("2.0.0", "1.0.0", ct);
    await _execAsync("ALTER TABLE wh_schema_migrations DISABLE TRIGGER wh_schema_migrations_applied_by", ct);
    await _execAsync("""
      INSERT INTO wh_schema_migrations (file_name, content_hash, version_id, status, owner)
      VALUES ('gate:old-applied', 'a', @v, 1, 'whizbang'), ('gate:old-skipped', 'a', @v, 3, 'whizbang')
      """, ct, ("v", first));
    await _execAsync("ALTER TABLE wh_schema_migrations ENABLE TRIGGER wh_schema_migrations_applied_by", ct);

    await _execAsync("UPDATE wh_schema_migrations SET version_id = @v, status = 3 WHERE file_name LIKE 'gate:old-%'", ct, ("v", second));

    await Assert.That(await _scalarAsync<object>("SELECT applied_version_id FROM wh_schema_migrations WHERE file_name = 'gate:old-applied'", ct))
      .IsEqualTo(first);
    await Assert.That(await _scalarAsync<object>("SELECT applied_version_id FROM wh_schema_migrations WHERE file_name = 'gate:old-skipped'", ct))
      .IsEqualTo(DBNull.Value);
  }

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task ARowLastAppliedBeforeTheRecord_AndNotWrittenSince_IsReadAsAppliedByItsVersionAsync(CancellationToken ct) {
    var library = await _ledgerLibraryAsync(ct);
    var file = await _lastWhizbangMigrationAsync(ct);
    var newer = await _versionAsync("1000.0.0", "unknown", ct);
    await _execAsync("ALTER TABLE wh_schema_migrations DISABLE TRIGGER wh_schema_migrations_applied_by", ct);
    // A content this build does not define (#2553): a change it defines identically is current, whoever applied it.
    await _execAsync(
      // Last applied before the record (359), so before reversals were recorded (386) too: it cannot be reversed.
      "UPDATE wh_schema_migrations SET version_id = @v, status = 2, applied_version_id = NULL, content_hash = 'applied-by-a-newer-version', reversal = NULL, down_sql = NULL WHERE file_name = @f",
      ct, ("v", newer), ("f", file));
    await _execAsync("ALTER TABLE wh_schema_migrations ENABLE TRIGGER wh_schema_migrations_applied_by", ct);

    var assessment = await _assessor(library, null).AssessAsync(ct);

    await Assert.That(assessment.Verdict).IsEqualTo(StartupVerdict.StandDown);
    await Assert.That(assessment.Reason).Contains($"{file} (applied by library 1000.0.0, application unknown)");
  }

  // ── the gate ───────────────────────────────────────────────────────

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task AnApplicationRollback_WithNothingMigratedSince_ServesAsync(CancellationToken ct) {
    var library = await _ledgerLibraryAsync(ct);
    await _restampAsync(await _versionAsync(library, "2.0.0", ct), ct);

    var assessment = await _assessor(library, "1.9.0").AssessAsync(ct);

    await Assert.That(assessment.Verdict).IsNotEqualTo(StartupVerdict.StandDown)
      .Because("2.0.0's passes applied nothing: a rollback to 1.9.0 is no outage. " + assessment.Reason);
  }

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task AnApplicationRollback_AfterAnApplicationSchemaChange_StandsDown_NamingItAsync(CancellationToken ct) {
    var library = await _ledgerLibraryAsync(ct);
    var newer = await _versionAsync(library, "2.0.0", ct);
    await _execAsync("""
      INSERT INTO wh_schema_migrations (file_name, content_hash, version_id, status, owner)
      VALUES ('wh_per_rollback_probe', 'new-columns', @v, 1, 'perspective')
      """, ct, ("v", newer));

    var assessment = await _assessor(library, "1.9.0").AssessAsync(ct);

    await Assert.That(assessment.Verdict).IsEqualTo(StartupVerdict.StandDown);
    await Assert.That(assessment.Reason).IsEqualTo(
      $"application schema: since this instance's version (library {library}, application 1.9.0), 1 {SINCE}: wh_per_rollback_probe (applied by "
      + $"library {library}, application 2.0.0); a rollback runs only when every change since this version can be "
      + "reversed; standing down: never apply anything, hold the data plane, report not-ready-while-alive");
  }

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task AWizbangRollback_AfterAWizbangMigration_StandsDown_NamingItAsync(CancellationToken ct) {
    var library = await _ledgerLibraryAsync(ct);
    var file = await _lastWhizbangMigrationAsync(ct);
    await _applyAsync(file, await _versionAsync("1000.0.0", "unknown", ct), ct);

    var assessment = await _assessor(library, null).AssessAsync(ct);

    await Assert.That(assessment.Verdict).IsEqualTo(StartupVerdict.StandDown);
    await Assert.That(assessment.Reason).Contains($"1 {SINCE}: {file} (applied by library 1000.0.0, application unknown)");
  }

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task AWizbangRollback_WithNothingMigratedSince_ServesAsync(CancellationToken ct) {
    var library = await _ledgerLibraryAsync(ct);
    await _restampAsync(await _versionAsync("1000.0.0", "unknown", ct), ct);

    var assessment = await _assessor(library, null).AssessAsync(ct);

    await Assert.That(assessment.Verdict).IsNotEqualTo(StartupVerdict.StandDown)
      .Because("a newer library whose passes changed nothing left nothing this binary cannot serve: " + assessment.Reason);
  }

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task EqualVersions_DoNothingAsync(CancellationToken ct) {
    var library = await _ledgerLibraryAsync(ct);

    var assessment = await _assessor(library, null).AssessAsync(ct);

    await Assert.That(assessment.Verdict).IsNotEqualTo(StartupVerdict.StandDown).Because(assessment.Reason);
  }

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task AStepRow_IsProgress_NotAChangeAsync(CancellationToken ct) {
    var newer = await _versionAsync("1000.0.0", "9.0.0", ct);
    await _execAsync("""
      INSERT INTO wh_schema_migrations (file_name, content_hash, version_id, status, owner)
      VALUES ('step:Ctx:rewrite', 'progress', @v, 1, 'step')
      """, ct, ("v", newer));

    var assessment = await _assessor(await _ledgerLibraryAsync(ct), null).AssessAsync(ct);

    await Assert.That(assessment.Verdict).IsNotEqualTo(StartupVerdict.StandDown).Because(assessment.Reason);
  }

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task OnALedgerOlderThanTheRecord_WhoeverLastStampedARow_IsTakenToHaveAppliedItAsync(CancellationToken ct) {
    // Before 359 the ledger cannot say who applied a change; the version that last stamped a row is the closest it
    // comes, so a newer library there stands down as it did before (#1992).
    var library = await _ledgerLibraryAsync(ct);
    await _execAsync("ALTER TABLE wh_schema_migrations DROP COLUMN applied_version_id CASCADE", ct);
    await _execAsync("DROP TRIGGER IF EXISTS wh_schema_migrations_applied_by ON wh_schema_migrations", ct);
    await _restampAsync(await _versionAsync("1000.0.0", "unknown", ct), ct);
    // One change this build does not define (#2553): the rest it defines identically, and they are current.
    // A ledger older than 359 is older than the reversal record (386) too: the change cannot be reversed.
    await _execAsync("UPDATE wh_schema_migrations SET content_hash = 'applied-by-a-newer-version', reversal = NULL, down_sql = NULL WHERE file_name = @f",
      ct, ("f", await _lastWhizbangMigrationAsync(ct)));

    var assessment = await _assessor(library, null).AssessAsync(ct);

    await Assert.That(assessment.Verdict).IsEqualTo(StartupVerdict.StandDown);
    await Assert.That(assessment.Reason).Contains("(applied by library 1000.0.0, application unknown)");
  }

  // ── #2553: a restored database is judged by what was applied ────────

  /// <summary>
  /// A database restored from another environment: every change its ledger records was applied by that environment's
  /// release, whose application version (here <c>1.63.0-rc.3</c>) is SemVer-higher than a preview build's, over the hashes
  /// the pass writes. Who applied each row is rewritten as the restore would leave it, with the trigger off.
  /// </summary>
  private async Task _restoreFromAnotherEnvironmentAsync(string library, CancellationToken ct) {
    var restored = await _versionAsync(library, "1.63.0-rc.3", ct);
    await _execAsync("ALTER TABLE wh_schema_migrations DISABLE TRIGGER wh_schema_migrations_applied_by", ct);
    await _execAsync("UPDATE wh_schema_migrations SET version_id = @v, applied_version_id = @v WHERE owner <> 'step'", ct, ("v", restored));
    await _execAsync("ALTER TABLE wh_schema_migrations ENABLE TRIGGER wh_schema_migrations_applied_by", ct);
  }

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task ARestoredDatabase_WhoseChangesThisBuildDefinesIdentically_ServesWhateverVersionAppliedThemAsync(CancellationToken ct) {
    _waits!.Step("reading the ledger");
    var library = await _ledgerLibraryAsync(ct);
    await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM wh_schema_migrations WHERE owner = 'perspective'", ct))
      .IsGreaterThan(0).Because("the scenario needs the application's own schema changes in the ledger");
    _waits.Step("restoring the ledger as another environment left it");
    await _restoreFromAnotherEnvironmentAsync(library, ct);

    _waits.Step("assessing");
    var assessment = await _assessor(library, "0.0.0-preview.restored").AssessAsync(ct);
    _waits.Step("assessed");

    await Assert.That(assessment.Verdict).IsNotEqualTo(StartupVerdict.StandDown).Because(assessment.Reason);
    await Assert.That(assessment.Rollback).IsNull()
      .Because("nothing this build defines identically is rolled back, whoever applied it: " + assessment.Reason);
  }

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task ARestoredDatabase_WithAChangeThisBuildDoesNotDefine_StillGoesThroughTheGate_NamingOnlyThatChangeAsync(CancellationToken ct) {
    var library = await _ledgerLibraryAsync(ct);
    await _restoreFromAnotherEnvironmentAsync(library, ct);
    var restored = await _versionAsync(library, "1.63.0-rc.3", ct);
    await _execAsync("""
      INSERT INTO wh_schema_migrations (file_name, content_hash, version_id, status, owner)
      VALUES ('perspective:wh_per_only_the_other_environment_has', 'its-columns', @v, 1, 'perspective')
      """, ct, ("v", restored));

    var assessment = await _assessor(library, "0.0.0-preview.restored").AssessAsync(ct);

    await Assert.That(assessment.Verdict).IsEqualTo(StartupVerdict.StandDown);
    await Assert.That(assessment.Reason).Contains(
      $"1 {SINCE}: perspective:wh_per_only_the_other_environment_has (applied by library {library}, application 1.63.0-rc.3)");
  }

  [Test]
  public async Task TheVerdict_JudgesAChangeThisBuildDefinesIdentically_AsCurrentAsync() {
    var restored = _appliedSince with { ContentHash = "this-builds-hash" };

    var verdict = PostgresStartupAssessment.ComputeVerdict(_me, [restored], [],
      defined: new Dictionary<string, string>(StringComparer.Ordinal) { [restored.Name] = "this-builds-hash" });

    await Assert.That(verdict.Verdict).IsEqualTo(StartupVerdict.Serve).Because(verdict.Reason);
  }

  // ── the incompatibility override (owner decision, #2022) ─────────────

  private static readonly VersionSighting _me = new("1.0.0", "1.9.0", Guid.Parse("0199dddd-0000-0000-0000-000000000001"));
  private static readonly AppliedSchemaChange _appliedSince = new("perspective:wh_per_orders", SchemaChangeKind.Application, "1.0.0", "2.0.0");
  private static readonly SchemaGateOverrides _overrideBoth = SchemaGateOverrides.Both(overrideIncompatibility: true, allowLossyRollback: false);
  private static readonly SchemaGateOverrides _lossyBoth = SchemaGateOverrides.Both(overrideIncompatibility: false, allowLossyRollback: true);

  [Test]
  public async Task TheOverride_LetsAnIncompatibleInstanceServe_WithoutAMigration_AndCarriesTheFullReasonAsync() {
    var refused = PostgresStartupAssessment.ComputeVerdict(_me, [_appliedSince], []);
    var overridden = PostgresStartupAssessment.ComputeVerdict(_me, [_appliedSince], [], overrides: _overrideBoth);

    await Assert.That(refused.Verdict).IsEqualTo(StartupVerdict.StandDown);
    await Assert.That(refused.OverriddenReason).IsNull();
    await Assert.That(overridden.Verdict).IsEqualTo(StartupVerdict.Serve)
      .Because("#2553: the application's schema is served as it is, and the W! migrations, with nothing applied since, still run");
    await Assert.That(overridden.HoldsApplication).IsTrue().Because("the override never migrates the application backward");
    await Assert.That(overridden.OverriddenReason).IsEqualTo(refused.Reason)
      .Because("the same detail the stand-down error carries");
    await Assert.That(overridden.Reason).Contains(UpgradeOrder.OVERRIDE_INCOMPATIBILITY_KEY);
  }

  [Test]
  public async Task TheOverride_NeverOverridesANewerVersionOnlineAsync() {
    VersionSighting[] online = [new("1.0.0", "2.0.0", Guid.Parse("0199dddd-0000-0000-0000-000000000002"))];

    var withAppliedSince = PostgresStartupAssessment.ComputeVerdict(_me, [_appliedSince], online, overrides: _overrideBoth);
    var alone = PostgresStartupAssessment.ComputeVerdict(_me, [new AppliedSchemaChange("100_X.sql", SchemaChangeKind.Platform, "1.0.0", null)],
      online, overrides: _overrideBoth);

    await Assert.That(withAppliedSince.Verdict).IsEqualTo(StartupVerdict.StandDown);
    await Assert.That(withAppliedSince.Reason).Contains("is online with application version 2.0.0");
    await Assert.That(alone.Verdict).IsEqualTo(StartupVerdict.StandDown).Because("the cluster-wide stand-down is not an incompatibility");
    await Assert.That(alone.OverriddenReason).IsNull();
  }

  [Test]
  public async Task TheOverride_OnACompatibleInstance_ChangesNothingAsync() {
    var verdict = PostgresStartupAssessment.ComputeVerdict(_me,
      [new AppliedSchemaChange("100_X.sql", SchemaChangeKind.Platform, "1.0.0", null)], [], overrides: _overrideBoth);

    await Assert.That(verdict.Verdict).IsEqualTo(StartupVerdict.Serve);
    await Assert.That(verdict.OverriddenReason).IsNull();
  }

  [Test]
  [Arguments(null)]
  [Arguments("not-a-version")]
  public async Task TheOverride_NeverServesABuildThatCannotSayWhatItIsAsync(string? library) {
    var verdict = PostgresStartupAssessment.ComputeVerdict(new VersionSighting(library, null), [_appliedSince], [], overrides: _overrideBoth);

    await Assert.That(verdict.Verdict).IsEqualTo(StartupVerdict.StandDown);
    await Assert.That(verdict.OverriddenReason).IsNull();
  }

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task TheOverride_AgainstTheRealLedger_ServesWhatTheGateRefusesAsync(CancellationToken ct) {
    var library = await _ledgerLibraryAsync(ct);
    var file = await _lastWhizbangMigrationAsync(ct);
    await _applyAsync(file, await _versionAsync("1000.0.0", "unknown", ct), ct);

    var refused = await _assessor(library, null).AssessAsync(ct);
    var overridden = await _assessor(library, null, overrideIncompatibility: true).AssessAsync(ct);

    await Assert.That(refused.Verdict).IsEqualTo(StartupVerdict.StandDown);
    await Assert.That(overridden.Verdict).IsEqualTo(StartupVerdict.Current);
    await Assert.That(overridden.OverriddenReason).IsEqualTo(refused.Reason);
  }

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task TheOverrideRecord_IsWrittenOnlyWhereThereIsARowAndAPlaceForItAsync(CancellationToken ct) {
    NpgsqlConnection open() => new(ConnectionString);
    var instance = (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New();
    await _execAsync("""
      SELECT record_heartbeat(@id, 'svc', 'host', 1, '{}'::jsonb, 'Running', '1.0.0', 90, 'pooled', NULL)
      """, ct, ("id", instance));

    await Assert.That(await Whizbang.Data.Postgres.SchemaBootstrapPhase.RecordIncompatibilityOverrideAsync(open, "public", instance, "why", ct)).IsTrue();
    await Assert.That(await _scalarAsync<string>("SELECT incompatibility_override FROM wh_service_instances WHERE instance_id = @id", ct, ("id", instance)))
      .IsEqualTo("why");
    await Assert.That(await Whizbang.Data.Postgres.SchemaBootstrapPhase.RecordIncompatibilityOverrideAsync(
      open, "", (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New(), "why", ct)).IsFalse().Because("no row to write it on");

    await _execAsync("ALTER TABLE wh_service_instances DROP COLUMN incompatibility_override", ct);
    await Assert.That(await Whizbang.Data.Postgres.SchemaBootstrapPhase.RecordIncompatibilityOverrideAsync(open, "public", instance, "why", ct)).IsFalse()
      .Because("a schema older than 360 has no place for it, and the start goes on");
    await Assert.That(async () => await Whizbang.Data.Postgres.SchemaBootstrapPhase.RecordIncompatibilityOverrideAsync(open, "public", instance, " ", ct))
      .Throws<ArgumentException>();
  }

  // ── #2122: a rollback runs when every change since can be reversed ──

  private static readonly AppliedSchemaChange _reversible = _appliedSince with { Reversal = SchemaChangeReversal.Reversible };
  private static readonly AppliedSchemaChange _lossy = _appliedSince with { Reversal = SchemaChangeReversal.Lossy };

  [Test]
  public async Task EveryChangeSinceReversible_MigratesWithARollbackOwed_NamingWhatItReversesAsync() {
    var verdict = PostgresStartupAssessment.ComputeVerdict(_me, [_reversible], []);

    await Assert.That(verdict.Verdict).IsEqualTo(StartupVerdict.Migrate)
      .Because("the elected migrator rolls the schema back to this version, then migrates as usual");
    await Assert.That(verdict.Rollback).IsNotNull();
    await Assert.That(verdict.Rollback!.Changes).IsEquivalentTo([_reversible]);
    await Assert.That(verdict.Rollback.AllowLossy).IsFalse();
    await Assert.That(verdict.Reason).Contains("every one can be reversed: rolling back perspective:wh_per_orders");
  }

  [Test]
  public async Task ALossyChange_StandsDown_UnlessTheOperatorAllowsItAsync() {
    var refused = PostgresStartupAssessment.ComputeVerdict(_me, [_lossy], []);
    var allowed = PostgresStartupAssessment.ComputeVerdict(_me, [_lossy], [], overrides: _lossyBoth);

    await Assert.That(refused.Verdict).IsEqualTo(StartupVerdict.StandDown);
    await Assert.That(refused.Reason).Contains(UpgradeOrder.ALLOW_LOSSY_ROLLBACK_KEY);
    await Assert.That(refused.Rollback).IsNull();
    await Assert.That(allowed.Verdict).IsEqualTo(StartupVerdict.Migrate);
    await Assert.That(allowed.Rollback!.AllowLossy).IsTrue();
  }

  [Test]
  public async Task AReversibleChange_StillStandsDown_WhileANewerVersionIsOnlineAsync() {
    VersionSighting[] online = [new("1.0.0", "2.0.0", Guid.Parse("0199dddd-0000-0000-0000-000000000002"))];

    var verdict = PostgresStartupAssessment.ComputeVerdict(_me, [_reversible], online);

    await Assert.That(verdict.Verdict).IsEqualTo(StartupVerdict.StandDown).Because("the newer version online rule still wins");
    await Assert.That(verdict.Rollback).IsNull();
  }

  /// <summary>
  /// The EF Core pass records how each library migration it applies is reversed, as the migration's header declares. The
  /// generator emits each migration's text with its lines indented, so a header read only at the start of a line was
  /// never found and every migration counted as irreversible on this driver.
  /// </summary>
  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task ThePass_RecordsHowEachLibraryMigrationIsReversed_AsItsHeaderDeclaresAsync(CancellationToken ct) {
    var recorded = await _scalarAsync<string>("""
      SELECT string_agg(left(file_name, 4) || '=' || coalesce(reversal, 'none'), ',' ORDER BY file_name)
      FROM wh_schema_migrations WHERE file_name ~ '^(1200|1204|386)_'
      """, ct);
    var reverse = await _scalarAsync<string>("SELECT coalesce(down_sql, '') FROM wh_schema_migrations WHERE file_name LIKE '1200\\_%'", ct);

    await Assert.That(recorded).IsEqualTo("1200=reversible,1204=lossy,386_=irreversible");
    await Assert.That(reverse).Contains("wh_open_stream_order_gate").Because("a reversible migration carries its reverse script");
  }

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task TheLedger_RecordsHowEachChangeIsReversed_AndAssessReadsItAsync(CancellationToken ct) {
    var library = await _ledgerLibraryAsync(ct);
    var newer = await _versionAsync(library, "2.0.0", ct);
    await _execAsync("""
      INSERT INTO wh_schema_migrations (file_name, content_hash, version_id, status, owner, reversal, down_sql)
      VALUES ('wh_per_reversible_probe', 'h', @v, 1, 'perspective', 'reversible', 'SELECT 1')
      """, ct, ("v", newer));

    var assessment = await _assessor(library, "1.9.0").AssessAsync(ct);

    await Assert.That(assessment.Verdict).IsEqualTo(StartupVerdict.Migrate).Because(assessment.Reason);
    await Assert.That(assessment.Rollback!.Changes.Single().Name).IsEqualTo("wh_per_reversible_probe");
    await Assert.That(assessment.Rollback.Changes.Single().Reversal).IsEqualTo(SchemaChangeReversal.Reversible);
  }

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task AReapplyThatRecordsNoReversal_ForgetsTheOneBeforeAsync(CancellationToken ct) {
    var first = await _versionAsync("1.0.0", "1.0.0", ct);
    var second = await _versionAsync("2.0.0", "1.0.0", ct);
    await _execAsync("""
      INSERT INTO wh_schema_migrations (file_name, content_hash, version_id, status, owner, reversal, down_sql)
      VALUES ('gate:reversal', 'a', @v, 1, 'whizbang', 'reversible', 'SELECT 1')
      """, ct, ("v", first));
    await _execAsync("UPDATE wh_schema_migrations SET version_id = @v, status = 3 WHERE file_name = 'gate:reversal'", ct, ("v", second));
    await Assert.That(await _scalarAsync<object>("SELECT reversal FROM wh_schema_migrations WHERE file_name = 'gate:reversal'", ct))
      .IsEqualTo("reversible").Because("a skip applies nothing, and the reversal recorded stands");

    await _execAsync("UPDATE wh_schema_migrations SET version_id = @v, content_hash = 'b', status = 2 WHERE file_name = 'gate:reversal'", ct, ("v", second));

    await Assert.That(await _scalarAsync<object>("SELECT coalesce(reversal, 'none') FROM wh_schema_migrations WHERE file_name = 'gate:reversal'", ct))
      .IsEqualTo("none").Because("a re-apply by a writer that records no reversal must not inherit the earlier one");
  }

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task APerspectiveTableThePassBuilt_IsRecordedAsLossy_WithItsDrop_AndTheAssociationsAsReversibleAsync(CancellationToken ct) {
    var perspective = await _scalarAsync<string>(
      "SELECT reversal || '|' || down_sql FROM wh_schema_migrations WHERE owner = 'perspective' ORDER BY file_name LIMIT 1", ct);
    var associations = await _scalarAsync<string>(
      "SELECT reversal FROM wh_schema_migrations WHERE owner = 'association' LIMIT 1", ct);
    var library = await _scalarAsync<object>(
      "SELECT coalesce(reversal, 'not recorded') FROM wh_schema_migrations WHERE owner = 'whizbang' ORDER BY file_name LIMIT 1", ct);

    await Assert.That(perspective).StartsWith("lossy|DROP TABLE IF EXISTS ")
      .Because("undoing a table the newer version added discards the rows it projected into it");
    await Assert.That(associations).IsEqualTo("reversible")
      .Because("the older version's own pass registers its associations again");
    await Assert.That(library).IsEqualTo("not recorded").Because("every migration before #2122 is irreversible");
  }

  [Test]
  [Timeout(HANG_GUARD_MILLISECONDS)]
  public async Task OnALedgerOlderThanTheReversalRecord_EveryChangeSinceIsIrreversibleAsync(CancellationToken ct) {
    // Before 386 the ledger cannot say how a change is reversed, so a change applied since this version stands it down
    // exactly as before #2122.
    var library = await _ledgerLibraryAsync(ct);
    await _execAsync("ALTER TABLE wh_schema_migrations DROP COLUMN reversal, DROP COLUMN down_sql", ct);
    var newer = await _versionAsync(library, "2.0.0", ct);
    await _execAsync("""
      INSERT INTO wh_schema_migrations (file_name, content_hash, version_id, status, owner)
      VALUES ('wh_per_before_the_record', 'h', @v, 1, 'perspective')
      """, ct, ("v", newer));

    var assessment = await _assessor(library, "1.9.0").AssessAsync(ct);

    await Assert.That(assessment.Verdict).IsEqualTo(StartupVerdict.StandDown);
    await Assert.That(assessment.Reason).Contains($"1 {SINCE}: wh_per_before_the_record");
    await Assert.That(assessment.Rollback).IsNull();
  }
}
