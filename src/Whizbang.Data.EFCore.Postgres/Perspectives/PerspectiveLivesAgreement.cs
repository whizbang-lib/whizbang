// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Startup;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Perspectives;

/// <summary>
/// One perspective table whose catalog and Entity Framework model disagree on whether it keeps a stream's records by
/// their life (#3159).
/// </summary>
/// <param name="Context">The context whose model maps the table.</param>
/// <param name="Table">The table, as the framework's statements name it.</param>
/// <param name="ModelMapsLives">Whether the model maps the row's life (<c>deleted_id</c>).</param>
/// <param name="CatalogShape">The table's shape as its catalog says.</param>
/// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLivesAgreementTests.cs</tests>
public sealed record PerspectiveLivesDisagreement(string Context, string Table, bool ModelMapsLives, PerspectiveLifeKeyShape CatalogShape) {
  /// <summary>The disagreement in words: which side keeps lives, and what a read and a write would each take as live.</summary>
  /// <returns>One line naming the context and the table.</returns>
  public override string ToString() => ModelMapsLives
    ? $"{Context} maps the lives of {Table}, which has no deleted_id column: every read through the model fails while "
      + "writes go to the table as it is (has the perspective schema pass run on this database?)"
    : $"{Table} keeps lives (deleted_id, {CatalogShape}) and {Context} maps none: a read through the model takes a deleted "
      + "record for a live one, while a write narrows to the live record (map the row's life, as the generated configuration does)";
}

/// <summary>
/// Whether a perspective table keeps a stream's records by their life (#3159) is decided twice: from the catalog, by the
/// writes (<see cref="PerspectiveLifeKeys"/>), and from the Entity Framework model, by the reads through it
/// (<see cref="EFCorePerspectiveLives"/>). They agree whenever the schema pass has run and the model is the generated
/// one; when they do not, a read and a write disagree on which record is live. This finds every table of a context where
/// they disagree; a table the database does not hold is left out. A table midway through its key migration to <c>(id, deleted_id)</c> already has the life columns, so it
/// agrees with a model that maps them at every stage.
/// </summary>
/// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLivesAgreementTests.cs</tests>
internal static class PerspectiveLivesAgreement {
  /// <summary>The tables of <paramref name="context"/>'s perspective rows whose catalog and model disagree on lives.</summary>
  /// <param name="context">The context; its connection is opened for the read when it is closed, and closed again.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>One entry per disagreeing table, in table order; none when every table agrees.</returns>
  public static async Task<IReadOnlyList<PerspectiveLivesDisagreement>> FindAsync(DbContext context, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(context);
    var rows = context.Model.GetEntityTypes()
      .Where(static e => e.ClrType.IsGenericType && e.ClrType.GetGenericTypeDefinition() == typeof(PerspectiveRow<>)
        && PerspectiveRowTables.TableOf(e) is not null)
      .Select(static e => (
        Table: PgIdentifier.QualifyPrefix(e.GetSchema()) + PgIdentifier.Quote(PerspectiveRowTables.TableOf(e)!),
        Maps: e.FindProperty(PerspectiveLives.KEY_MEMBER) is not null))
      .OrderBy(static r => r.Table, StringComparer.Ordinal)
      .ToList();
    if (rows.Count == 0) {
      return [];
    }
    var name = TypeNameFormatter.ForLog(context.GetType());
    var connection = (NpgsqlConnection)context.Database.GetDbConnection();
    var transaction = (NpgsqlTransaction?)context.Database.CurrentTransaction?.GetDbTransaction();
    var openedHere = connection.State != ConnectionState.Open;
    if (openedHere) {
      await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
    }
    try {
      var disagreements = new List<PerspectiveLivesDisagreement>();
      foreach (var (table, maps) in rows) {
        // A table that does not exist has nothing to disagree on: no read or write reaches it, and any that tries fails.
        // A context maps every perspective its assembly declares, and a database holds the tables of those it serves.
        if (!await _existsAsync(connection, transaction, table, cancellationToken).ConfigureAwait(false)) {
          continue;
        }
        var shape = await PerspectiveLifeKeys.ReadShapeAsync(connection, transaction, table, cancellationToken).ConfigureAwait(false);
        if ((shape != PerspectiveLifeKeyShape.NoLives) != maps) {
          disagreements.Add(new PerspectiveLivesDisagreement(name, table, maps, shape));
        }
      }
      return disagreements;
    } finally {
      if (openedHere) {
        await connection.CloseAsync().ConfigureAwait(false);
      }
    }
  }

  private static async Task<bool> _existsAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, string table, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand("SELECT to_regclass($1) IS NOT NULL", connection, transaction);
    command.Parameters.AddWithValue(table);
    return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }
}

/// <summary>
/// The <c>PerspectiveLives</c> startup step (#3159): before an instance becomes ready, every perspective table of every
/// context the Postgres driver registered must keep lives in its catalog exactly when the context's model maps them. A
/// table where they disagree stops startup, naming the table and each side's answer
/// (<see cref="PerspectiveLivesDisagreeException"/>), rather than letting a read and a write disagree on which record is
/// live.
/// </summary>
/// <remarks>
/// Runs on every instance after <c>Migrate</c>, so the schema pass has added the life columns to every table this build
/// declares. One catalog read per perspective table; nothing is written.
/// </remarks>
/// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLivesAgreementTests.cs</tests>
public sealed partial class PerspectiveLivesAgreementStartupStep : IStartupStep {
  /// <summary>The step's name.</summary>
  public const string STEP_NAME = "PerspectiveLives";

  private readonly IServiceProvider _services;
  private readonly IReadOnlyList<Type> _contexts;
  private readonly ILogger<PerspectiveLivesAgreementStartupStep> _logger;

  /// <summary>Creates the step.</summary>
  /// <param name="services">The host's services, which resolve each context in a scope of its own.</param>
  /// <param name="contexts">The context types to check.</param>
  /// <param name="logger">Logs a refusal at Error.</param>
  public PerspectiveLivesAgreementStartupStep(
      IServiceProvider services, IReadOnlyList<Type> contexts, ILogger<PerspectiveLivesAgreementStartupStep> logger) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(contexts);
    ArgumentNullException.ThrowIfNull(logger);
    _services = services;
    _contexts = contexts;
    _logger = logger;
  }

  /// <summary>Makes the step from the host's services: every context the Postgres driver registered, and its logger.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  public static PerspectiveLivesAgreementStartupStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new PerspectiveLivesAgreementStartupStep(
      services,
      [.. services.GetServices<MaintenanceLaneContext>().Select(static c => c.DbContextType).Distinct()],
      services.GetService<ILogger<PerspectiveLivesAgreementStartupStep>>() ?? NullLogger<PerspectiveLivesAgreementStartupStep>.Instance);
  }

  /// <inheritdoc />
  public StartupStepDescriptor Descriptor { get; } = new() {
    Name = STEP_NAME,
    DependsOn = [FrameworkStartupSteps.MIGRATE],
    Blocking = true,
  };

  /// <inheritdoc />
  /// <exception cref="PerspectiveLivesDisagreeException">A table's catalog and its context's model disagree on lives.</exception>
  public async ValueTask<StartupStepReport> ExecuteAsync(CancellationToken cancellationToken) {
    var disagreements = new List<PerspectiveLivesDisagreement>();
    var tables = 0;
    foreach (var type in _contexts) {
      var scope = _services.CreateAsyncScope();
      await using (scope.ConfigureAwait(false)) {
        var context = (DbContext)scope.ServiceProvider.GetRequiredService(type);
        tables += context.Model.GetEntityTypes().Count(static e => e.FindProperty(PerspectiveLives.KEY_MEMBER) is not null);
        disagreements.AddRange(await PerspectiveLivesAgreement.FindAsync(context, cancellationToken).ConfigureAwait(false));
      }
    }
    if (disagreements.Count == 0) {
      return new StartupStepReport(StartupStepOutcome.Completed, string.Format(CultureInfo.InvariantCulture,
        "{0} context(s): every perspective table keeps lives exactly where its model maps them ({1} mapped)", _contexts.Count, tables));
    }
    var refusal = new PerspectiveLivesDisagreeException(disagreements);
    LogRefused(_logger, refusal.Message);
    throw refusal;
  }

  [LoggerMessage(Level = LogLevel.Error, Message = "{Refusal}")]
  static partial void LogRefused(ILogger logger, string refusal);
}

/// <summary>
/// Perspective tables whose catalog and Entity Framework model disagree on whether they keep a stream's records by their
/// life (#3159): a read through the model and a write would disagree on which record is live, so the instance does not
/// become ready.
/// </summary>
/// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLivesAgreementTests.cs:TheStartupStep_RefusesADisagreement_NamingTheTableAndEachSideAsync</tests>
public sealed class PerspectiveLivesDisagreeException : InvalidOperationException {
  /// <summary>Creates the refusal with no table named.</summary>
  public PerspectiveLivesDisagreeException()
    : this("Perspective tables' catalog and Entity Framework model disagree on record lives") { }

  /// <summary>Creates the refusal with a message of its own.</summary>
  /// <param name="message">The message.</param>
  public PerspectiveLivesDisagreeException(string message) : base(message) => Disagreements = [];

  /// <summary>Creates the refusal with a message and its cause.</summary>
  /// <param name="message">The message.</param>
  /// <param name="innerException">The cause.</param>
  public PerspectiveLivesDisagreeException(string message, Exception innerException)
    : base(message, innerException) => Disagreements = [];

  /// <summary>Creates the exception.</summary>
  /// <param name="disagreements">Each table where the two disagree.</param>
  public PerspectiveLivesDisagreeException(IReadOnlyList<PerspectiveLivesDisagreement> disagreements)
    : base(_message(disagreements)) {
    Disagreements = disagreements;
  }

  /// <summary>Each table where the catalog and the model disagree.</summary>
  public IReadOnlyList<PerspectiveLivesDisagreement> Disagreements { get; }

  private static string _message(IReadOnlyList<PerspectiveLivesDisagreement> disagreements) {
    ArgumentNullException.ThrowIfNull(disagreements);
    var text = new StringBuilder("Perspective tables whose catalog and Entity Framework model disagree on record lives, so a "
      + "read and a write would disagree on which record is live:");
    foreach (var disagreement in disagreements) {
      text.Append(' ').Append(disagreement).Append(';');
    }
    return text.ToString();
  }
}
