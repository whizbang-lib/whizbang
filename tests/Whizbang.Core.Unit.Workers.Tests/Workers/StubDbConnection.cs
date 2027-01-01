// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;

namespace Whizbang.Core.Tests.Workers;

/// <summary>A connection told apart only by reference; it is never opened, so a test needs no server.</summary>
internal sealed class StubDbConnection : DbConnection {
#pragma warning disable CS8765
  public override string ConnectionString { get; set; } = "";
#pragma warning restore CS8765
  public override string Database => "";
  public override string DataSource => "";
  public override string ServerVersion => "0";
  public override System.Data.ConnectionState State => System.Data.ConnectionState.Closed;
  public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
  public override void Close() { }
  public override void Open() => throw new NotSupportedException();
  protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => throw new NotSupportedException();
  protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
}
