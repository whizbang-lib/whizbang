// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Startup;
using Whizbang.Data.EFCore.Postgres.Perspectives;
using Whizbang.Data.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// #3159: whether a perspective table keeps a stream's records by their life is decided from the catalog by the writes and
/// from the Entity Framework model by the reads. A table midway through its key migration agrees with the generated model
/// at every stage, and the read and the write narrow a statement to the live record with the same text. Where they
/// disagree (a model mapped over a table the schema pass has not reached, a context mapping no lives over a table that
/// keeps them) the <c>PerspectiveLives</c> startup step stops startup, naming the table and each side.
/// </summary>
/// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/PerspectiveLivesAgreement.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCorePerspectiveLives.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class PerspectiveLivesAgreementTests {
  private const string TABLE = "\"" + LivesDatabase.ORDER_TABLE + "\"";

  [Test]
  public async Task ATableMidwayThroughItsKeyMigration_AgreesWithTheModel_AndTheReadAndTheWriteNarrowAlike_AtEveryStageAsync() {
    await using var db = await LivesDatabase.CreateAsync("lv_agree_stage");
    await using var context = db.Context();
    var stages = new List<(PerspectiveLifeKeyShape Shape, int Disagreements, bool SamePredicate)>();

    async Task observeAsync() {
      await using var connection = new Npgsql.NpgsqlConnection(db.ConnectionString);
      await connection.OpenAsync();
      var shape = await PerspectiveLifeKeys.ReadShapeAsync(connection, null, TABLE, CancellationToken.None);
      stages.Add((shape, (await PerspectiveLivesAgreement.FindAsync(context, CancellationToken.None)).Count,
        EFCorePerspectiveLives.LivePredicate<LivesOrder>(context, "t.") == PerspectiveLifeKeys.LivePredicate(shape, "t.")));
    }

    // Keyed by its lives, as this release creates it; then as an earlier release's table stands midway through the
    // migration: the life columns added with the key still on id, then the unique index on (id, deleted_id) built.
    await observeAsync();
    var key = await db.ScalarAsync<string>($"SELECT conname::text FROM pg_constraint WHERE conrelid = '{TABLE}'::regclass AND contype = 'p'");
    await db.ExecuteAsync($"ALTER TABLE {TABLE} DROP CONSTRAINT \"{key}\", ADD PRIMARY KEY (id)");
    await observeAsync();
    await db.ExecuteAsync($"CREATE UNIQUE INDEX wh_test_lives_key ON {TABLE} (id, deleted_id)");
    await observeAsync();

    List<(PerspectiveLifeKeyShape, int, bool)> expected = [
      (PerspectiveLifeKeyShape.LivesKey, 0, true),
      (PerspectiveLifeKeyShape.SingleKey, 0, true),
      (PerspectiveLifeKeyShape.LivesIndexed, 0, true)];
    await Assert.That(stages).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("at every stage the table has the life columns, so the catalog keeps lives where the generated model maps them");
  }

  [Test]
  public async Task AModelMappedBeforeTheSchemaPassRan_DisagreesWithTheCatalogAsync() {
    await using var db = await LivesDatabase.CreateAsync("lv_agree_unmig");
    // An earlier release's table the schema pass has not reached: no life columns.
    await db.ExecuteAsync($"ALTER TABLE {TABLE} DROP COLUMN deleted_id CASCADE, DROP COLUMN deleted_at CASCADE");
    await using var context = db.Context();

    var disagreements = await PerspectiveLivesAgreement.FindAsync(context, CancellationToken.None);

    await Assert.That(disagreements.Select(d => (d.Context, d.ModelMapsLives, d.CatalogShape)))
      .IsEquivalentTo([(nameof(LivesDbContext), true, PerspectiveLifeKeyShape.NoLives)]);
    await Assert.That(disagreements[0].Table).EndsWith(TABLE);
    await Assert.That(disagreements[0].ToString()).Contains("has no deleted_id column");
  }

  // A context maps every perspective its assembly declares; a table this database does not hold is never read or written,
  // so it has nothing to disagree on.
  [Test]
  public async Task ATableTheDatabaseDoesNotHold_HasNothingToDisagreeOnAsync() {
    await using var db = await LivesDatabase.CreateAsync("lv_agree_none");
    await db.ExecuteAsync($"DROP TABLE \"{LivesDatabase.TICKET_TABLE}\" CASCADE");
    await using var context = db.Context();

    var disagreements = await PerspectiveLivesAgreement.FindAsync(context, CancellationToken.None);

    await Assert.That(disagreements).IsEmpty();
  }

  [Test]
  public async Task AContextThatMapsNoLives_OverATableThatKeepsThem_DisagreesWithTheCatalog_InsideTheCallersTransactionAsync() {
    await using var db = await LivesDatabase.CreateAsync("lv_agree_unmap");
    await using var context = new NoLivesContext(_options<NoLivesContext>(db));
    // A connection the caller opened, in its transaction, is read through and left open.
    await context.Database.OpenConnectionAsync();
    await using var transaction = await context.Database.BeginTransactionAsync();

    var disagreements = await PerspectiveLivesAgreement.FindAsync(context, CancellationToken.None);

    await Assert.That(disagreements.Select(d => (d.Context, d.ModelMapsLives, d.CatalogShape)))
      .IsEquivalentTo([(nameof(NoLivesContext), false, PerspectiveLifeKeyShape.LivesKey)]);
    await Assert.That(disagreements[0].Table).EndsWith(TABLE);
    await Assert.That(disagreements[0].ToString()).Contains("takes a deleted record for a live one");
    await Assert.That(context.Database.GetDbConnection().State).IsEqualTo(System.Data.ConnectionState.Open);
  }

  [Test]
  public async Task TheStartupStep_RefusesADisagreement_NamingTheTableAndEachSideAsync() {
    await using var db = await LivesDatabase.CreateAsync("lv_agree_step");
    await using var refusing = _services(db, logging: true, typeof(LivesDbContext), typeof(NoLivesContext), typeof(NoPerspectivesContext));
    await using var agreeing = _services(db, logging: false, typeof(LivesDbContext), typeof(NoPerspectivesContext));
    var step = PerspectiveLivesAgreementStartupStep.FromServices(refusing);

    var refusal = await Assert.ThrowsAsync<PerspectiveLivesDisagreeException>(async () => await step.ExecuteAsync(CancellationToken.None));
    var report = await PerspectiveLivesAgreementStartupStep.FromServices(agreeing).ExecuteAsync(CancellationToken.None);

    await Assert.That(step.Descriptor.Name).IsEqualTo(PerspectiveLivesAgreementStartupStep.STEP_NAME);
    await Assert.That(step.Descriptor.DependsOn).IsEquivalentTo([FrameworkStartupSteps.MIGRATE]);
    await Assert.That(step.Descriptor.Blocking).IsTrue();
    await Assert.That(refusal!.Disagreements.Select(d => d.Context)).IsEquivalentTo([nameof(NoLivesContext)])
      .Because("the generated context agrees and a context with no perspective rows has nothing to disagree on");
    await Assert.That(refusal.Message).Contains(TABLE).And.Contains(nameof(NoLivesContext));
    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Completed);
    await Assert.That(report.Reason).Contains("2 context(s)");
  }

  [Test]
  public async Task TheRefusal_CarriesItsTables_OrNoneWhenMadeFromAMessageAsync() {
    var inner = new InvalidOperationException("cause");

    await Assert.That(new PerspectiveLivesDisagreeException().Disagreements).IsEmpty();
    await Assert.That(new PerspectiveLivesDisagreeException("m").Message).IsEqualTo("m");
    await Assert.That(new PerspectiveLivesDisagreeException("m", inner).InnerException).IsSameReferenceAs(inner);
    await Assert.That(() => new PerspectiveLivesDisagreeException((IReadOnlyList<PerspectiveLivesDisagreement>)null!))
      .Throws<ArgumentNullException>();
  }

  private static ServiceProvider _services(LivesDatabase db, bool logging, params Type[] contexts) {
    var services = new ServiceCollection();
    if (logging) {
      services.AddLogging();
    }
    services.AddScoped(_ => db.Context());
    services.AddScoped(_ => new NoLivesContext(_options<NoLivesContext>(db)));
    services.AddScoped(_ => new NoPerspectivesContext(_options<NoPerspectivesContext>(db)));
    foreach (var context in contexts) {
      services.AddSingleton(new MaintenanceLaneContext(context, "db", null));
    }
    return services.BuildServiceProvider();
  }

  private static DbContextOptions<TContext> _options<TContext>(LivesDatabase db) where TContext : DbContext =>
    new DbContextOptionsBuilder<TContext>()
      .UseNpgsql(db.ConnectionString)
      // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options;

  /// <summary>A hand-configured context mapping the order rows with no life, as a context written before lives would.</summary>
  private sealed class NoLivesContext(DbContextOptions<NoLivesContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<PerspectiveRow<LivesOrder>>(entity => {
        entity.ToTable(LivesDatabase.ORDER_TABLE);
        entity.HasKey(r => r.Id);
        entity.Ignore(r => r.Data);
        entity.Ignore(r => r.Metadata);
        entity.Ignore(r => r.Scope);
        entity.Ignore(r => r.DeletedAt);
      });
  }

  /// <summary>
  /// A context with no perspective table: its one perspective row is mapped to a view, and its other entity is a generic
  /// type that is not a perspective row. It has nothing to agree on.
  /// </summary>
  private sealed class NoPerspectivesContext(DbContextOptions<NoPerspectivesContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<PerspectiveRow<LivesTicket>>(entity => {
        entity.ToView("wh_test_lives_ticket_view");
        entity.HasKey(r => r.Id);
        entity.Ignore(r => r.Data);
        entity.Ignore(r => r.Metadata);
        entity.Ignore(r => r.Scope);
        entity.Ignore(r => r.DeletedAt);
      });
      modelBuilder.SharedTypeEntity<Dictionary<string, object>>("wh_test_bag", bag => {
        bag.IndexerProperty<int>("Id");
        bag.HasKey("Id");
      });
    }
  }
}
