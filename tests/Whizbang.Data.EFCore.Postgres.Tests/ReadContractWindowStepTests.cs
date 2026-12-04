// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2773: the read-contract-window maintenance step asks <c>wh_close_read_contract_window</c> each cycle, so the window a
/// rolling deploy opened closes once the last instance of an earlier release is gone.
/// </summary>
/// <docs>fundamentals/perspectives/read-contract#the-rolling-deploy</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/ReadContractWindowStep.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class ReadContractWindowStepTests : EFCoreTestBase {
  [Test]
  public async Task Step_IsNamed_KeepsTheWindowOpenWhileAnEarlierReleaseIsLive_AndClosesItOnceItIsGoneAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await SharedVectorSqlTests._executeAsync(conn, "DELETE FROM wh_read_contract_window");
    var older = Guid.CreateVersion7();
    await SharedVectorSqlTests._executeAsync(conn,
      "SELECT record_heartbeat(@i, 'rc-svc', 'earlier-release', 1, '{}'::jsonb)", ("i", older));
    var step = ReadContractWindowStep.FromServices(_services());

    var whileLive = await step.CloseAsync(_services(), CancellationToken.None);
    await SharedVectorSqlTests._executeAsync(conn, "DELETE FROM wh_service_instances WHERE instance_id = @i", ("i", older));
    await step.RunAsync(_services(schema: null), CancellationToken.None);

    await Assert.That(step.Name).IsEqualTo("read-contract-window");
    await Assert.That(whileLive).IsEqualTo("open (0 of 1 live instances read the read contracts)");
    await Assert.That(await SharedVectorSqlTests._scalarAsync<bool>(conn, "SELECT _wh_read_contract_window_closed()")).IsTrue();
    await Assert.That(ReadContractWindowStep.FromServices(new ServiceCollection().BuildServiceProvider()).Name)
      .IsEqualTo("read-contract-window");
    await Assert.That(() => ReadContractWindowStep.FromServices(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new ReadContractWindowStep(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await step.CloseAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
  }

  private ServiceProvider _services(string? schema = "public") =>
    new ServiceCollection()
      .AddSingleton(new PostgresArchiveConnection(async ct => {
        var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
      }, schema))
      .AddSingleton(NullLoggerFactory.Instance)
      .BuildServiceProvider();
}
