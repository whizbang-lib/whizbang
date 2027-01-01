// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Observability;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.ReadOnlySession;

/// <summary>
/// #3019: the interceptor makes each command Entity Framework Core creates on an Npgsql connection a
/// <see cref="WhizbangNpgsqlCommand"/>, which leaves its statements for the attribution interceptor to record, and leaves a
/// command another interceptor already created, or a connection that is not Npgsql's, as it found them.
/// </summary>
/// <docs>fundamentals/workers/transient-database-failures#a-read-only-session</docs>
[Category("Shard1")]
public class WhizbangCommandCreationInterceptorTests {
  [Test]
  public async Task OnAnNpgsqlConnection_TheCommandIsTheFrameworksAsync() {
    await using var connection = new NpgsqlConnection("Host=localhost");

    var result = WhizbangCommandCreationInterceptor.Instance.CommandCreating(_creating(connection), default);

    await Assert.That(result.HasResult).IsTrue();
    await Assert.That(result.Result).IsTypeOf<WhizbangNpgsqlCommand>();
    await Assert.That(result.Result.Connection).IsSameReferenceAs(connection);
    result.Result.CommandText = "SELECT 1";
    await Assert.That(result.Result.CommandText).IsEqualTo("SELECT 1")
      .Because("EF Core's statements are attributed by its own interceptor, so this command leaves its text as set");
  }

  [Test]
  public async Task ACommandAnotherInterceptorCreated_IsLeftAsItIsAsync() {
    await using var connection = new NpgsqlConnection("Host=localhost");
    await using var theirs = connection.CreateWhizbangCommand();

    var result = WhizbangCommandCreationInterceptor.Instance.CommandCreating(
      _creating(connection), InterceptionResult<DbCommand>.SuppressWithResult(theirs));

    await Assert.That(result.Result).IsSameReferenceAs(theirs);
  }

  [Test]
  public async Task AConnectionThatIsNotNpgsqls_IsLeftToEntityFrameworkAsync() {
    await using var connection = new OtherConnection();

    var result = WhizbangCommandCreationInterceptor.Instance.CommandCreating(_creating(connection), default);

    await Assert.That(result.HasResult).IsFalse();
  }

  private static CommandCorrelatedEventData _creating(DbConnection connection) =>
    new(null!, static (_, _) => string.Empty, connection, null, DbCommandMethod.ExecuteReader, Guid.NewGuid(), Guid.NewGuid(),
      async: true, DateTimeOffset.UnixEpoch, CommandSource.Unknown);

  [SuppressMessage("Major Code Smell", "S3881", Justification = "A stand-in connection that is never opened.")]
  private sealed class OtherConnection : DbConnection {
    [AllowNull]
    public override string ConnectionString { get; set; } = string.Empty;
    public override string Database => string.Empty;
    public override string DataSource => string.Empty;
    public override string ServerVersion => string.Empty;
    public override ConnectionState State => ConnectionState.Closed;
    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
    public override void Close() { }
    public override void Open() => throw new NotSupportedException();
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
    protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
  }
}
