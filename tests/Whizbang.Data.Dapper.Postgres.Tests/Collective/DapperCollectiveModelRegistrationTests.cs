// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Startup;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.Dapper.Postgres.Tests.Collective;

/// <summary>
/// #3028 on the Dapper driver: <c>AddWhizbangPostgres</c> registers the <c>CollectiveModels</c> startup step, which
/// registers each model a collective handler names when the host starts. The SQL is covered by the EF Core
/// <c>CollectiveModelRegistrationSqlTests</c>.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#absences</docs>
[Category("Integration")]
public class DapperCollectiveModelRegistrationTests : PostgresTestBase {
  [Test]
  public async Task AddWhizbangPostgres_RegistersTheCollectiveModelsStep_WhichRegistersEachHandlersModelAsync() {
    var services = new ServiceCollection().AddWhizbangPostgres(ConnectionString, new JsonSerializerOptions(), false, (string?)null, null);
    services.AddLogging();
    services.AddSingleton<ICollectiveApplyRegistry>(new OneHandler());
    await using var provider = services.BuildServiceProvider();
    var step = provider.GetServices<IStartupStep>().OfType<CollectiveModelRegistrationStartupStep>().Single();

    var report = await step.ExecuteAsync(CancellationToken.None);

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Completed);
    await Assert.That(await conn.ExecuteScalarAsync<long>(
        "SELECT count(*) FROM wh_collective_models WHERE model_name = @m AND retired_at IS NULL",
        new { m = TypeNameFormatter.FormatClrTypeName(typeof(RegisteredModel)) }))
      .IsEqualTo(1L);
  }

  /// <summary>A model a collective handler names.</summary>
  public sealed record RegisteredModel {
    /// <summary>The record's id.</summary>
    public Guid Id { get; init; }
  }

  private sealed class OneHandler : ICollectiveApplyRegistry {
    public IReadOnlyList<CollectiveApplyEntry> Entries { get; } = [
      new(typeof(RegisteredModel), typeof(ICollectiveEvent), typeof(OneHandler), "Apply", default, default, static (_, _, _) => new object()),
    ];
  }
}
