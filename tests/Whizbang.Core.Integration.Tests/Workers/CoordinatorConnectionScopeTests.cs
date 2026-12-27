// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707

using System.Net;
using System.Net.Sockets;
using Npgsql;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Which connection <see cref="CoordinatorConnectionScope"/> opens. What a scope does with its connection afterwards (a
/// pinned one is not disposed, a DbContext's is left as found) needs a real server and is tested in
/// <c>CoordinatorConnectionScopeLifetimeTests</c>.
/// </summary>
/// <remarks>
/// Each candidate connection points at a listener of its own on the loopback address, which counts who connects and hangs
/// up. So the branch taken is read from which listener was reached, and the open fails at once. The connections have no
/// connect timeout: these tests used to read an unreachable address from the error, and a machine too busy to try it
/// within Npgsql's one second got a timeout that names no address.
/// </remarks>
/// <docs>fundamentals/workers/pinned-connection-pool</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/CoordinatorConnectionScope.cs</code-under-test>
public class CoordinatorConnectionScopeTests {

  [Test]
  public async Task AcquireAsync_NoPinnedContext_AttemptsToOpenFreshConnAsync() {
    await using var fresh = new HangUpServer();

    await Assert.That(async () => await CoordinatorConnectionScope.AcquireAsync(fresh.ConnectionString, CancellationToken.None))
      .Throws<NpgsqlException>();

    await Assert.That(fresh.Connections).IsEqualTo(1);
  }

  [Test]
  public async Task AcquireAsync_PinnedContextSet_PrefersPinnedOverFreshStringAsync() {
    await using var pinnedServer = new HangUpServer();
    await using var fresh = new HangUpServer();
    await using var pinned = new NpgsqlConnection(pinnedServer.ConnectionString);
    using var pin = PinnedConnectionContext.Push(pinned);

    await Assert.That(async () => await CoordinatorConnectionScope.AcquireAsync(fresh.ConnectionString, CancellationToken.None))
      .Throws<NpgsqlException>();

    await Assert.That(pinnedServer.Connections).IsEqualTo(1);
    await Assert.That(fresh.Connections).IsEqualTo(0);
  }

  [Test]
  public async Task AcquireForEfCoreAsync_NoPinnedContext_TriesToOpenSuppliedDbContextConnAsync() {
    await using var dbContextServer = new HangUpServer();
    await using var dbContextConn = new NpgsqlConnection(dbContextServer.ConnectionString);

    await Assert.That(async () => await CoordinatorConnectionScope.AcquireForEfCoreAsync(dbContextConn, CancellationToken.None))
      .Throws<NpgsqlException>();

    await Assert.That(dbContextServer.Connections).IsEqualTo(1);
  }

  [Test]
  public async Task AcquireForEfCoreAsync_PinnedContextSet_PrefersPinnedOverDbContextConnAsync() {
    await using var pinnedServer = new HangUpServer();
    await using var dbContextServer = new HangUpServer();
    await using var pinned = new NpgsqlConnection(pinnedServer.ConnectionString);
    await using var dbContextConn = new NpgsqlConnection(dbContextServer.ConnectionString);
    using var pin = PinnedConnectionContext.Push(pinned);

    await Assert.That(async () => await CoordinatorConnectionScope.AcquireForEfCoreAsync(dbContextConn, CancellationToken.None))
      .Throws<NpgsqlException>();

    await Assert.That(pinnedServer.Connections).IsEqualTo(1);
    await Assert.That(dbContextServer.Connections).IsEqualTo(0);
  }

  [Test]
  public async Task AcquireAsync_NullConnectionString_ThrowsAsync() {
    await Assert.That(async () =>
        await CoordinatorConnectionScope.AcquireAsync(connectionString: null!, CancellationToken.None))
      .Throws<ArgumentNullException>();
  }

  [Test]
  public async Task AcquireForEfCoreAsync_NullDbContextConn_ThrowsAsync() {
    await Assert.That(async () =>
        await CoordinatorConnectionScope.AcquireForEfCoreAsync(dbContextConnection: null!, CancellationToken.None))
      .Throws<ArgumentNullException>();
  }

  /// <summary>
  /// A canceled call says it was canceled, whichever connection it would have opened. Npgsql reads its connect clock before
  /// the token, so left to it a canceled open on a busy machine was reported as a timeout. A connection with no connection
  /// string shows who looks first: Npgsql refuses to open it whatever the token says.
  /// </summary>
  [Test]
  [Arguments(false, false)]
  [Arguments(false, true)]
  [Arguments(true, false)]
  [Arguments(true, true)]
  public async Task Acquire_CanceledToken_IsCanceledBeforeTheConnectionIsOpenedAsync(bool efCore, bool isPinned) {
    using var canceled = new CancellationTokenSource();
    await canceled.CancelAsync();
    await using var unopenable = new NpgsqlConnection();
    using var pin = PinnedConnectionContext.Push(isPinned ? unopenable : null);

    await Assert.That(async () => {
      _ = efCore
        ? await CoordinatorConnectionScope.AcquireForEfCoreAsync(unopenable, canceled.Token)
        : await CoordinatorConnectionScope.AcquireAsync("", canceled.Token);
    }).Throws<OperationCanceledException>();
  }

  /// <summary>A server that counts each connection it is given and closes it, so opening one fails at once.</summary>
  private sealed class HangUpServer : IAsyncDisposable {
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Task _serving;
    private int _connections;

    public HangUpServer() {
      _listener.Start();
      _serving = _serveAsync();
    }

    public int Connections => Volatile.Read(ref _connections);

    /// <summary>One plain connection for each open: no pool, no encryption to negotiate first, and no connect timeout.</summary>
    public string ConnectionString =>
      $"Host=127.0.0.1;Port={((IPEndPoint)_listener.LocalEndpoint).Port};Database=x;Username=x;Pooling=false;Timeout=0;SslMode=Disable;GssEncryptionMode=Disable";

    public async ValueTask DisposeAsync() {
      _listener.Stop();
      await _serving;
    }

    private async Task _serveAsync() {
      try {
        while (true) {
          using var client = await _listener.AcceptSocketAsync();
          _ = Interlocked.Increment(ref _connections);
        }
      } catch (Exception stopped) when (stopped is SocketException or ObjectDisposedException) {
        // DisposeAsync stopped the listener.
      }
    }
  }
}
