// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net.Sockets;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.Tests.Workers;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>
/// #2988: why the datastore cannot be reached, as one of a small closed set, so it is safe as a metric tag whatever the
/// driver's error says.
/// </summary>
/// <code-under-test>src/Whizbang.Core/OperatingMode/DatastoreConnection.cs</code-under-test>
/// <docs>operations/operating-mode/disconnected#reasons</docs>
[Category("OperatingMode")]
public class DatastoreFailureReasonsTests {
  [Test]
  [Arguments("28P01", DatastoreFailureReasons.AUTHENTICATION_FAILED)]
  [Arguments("28000", DatastoreFailureReasons.AUTHENTICATION_FAILED)]
  [Arguments("57P01", DatastoreFailureReasons.SERVER_SHUTTING_DOWN)]
  [Arguments("57P03", DatastoreFailureReasons.SERVER_SHUTTING_DOWN)]
  [Arguments("53300", DatastoreFailureReasons.SERVER_OVERLOADED)]
  [Arguments("08006", DatastoreFailureReasons.CONNECTION_LOST)]
  [Arguments("3D000", DatastoreFailureReasons.OTHER)]
  public async Task ASqlState_NamesItsReasonAsync(string sqlState, string reason) {
    await Assert.That(DatastoreFailureReasons.Of(FakeDbException.WithSqlState(sqlState))).IsEqualTo(reason);
  }

  [Test]
  [Arguments(SocketError.ConnectionRefused, DatastoreFailureReasons.CONNECTION_REFUSED)]
  [Arguments(SocketError.TimedOut, DatastoreFailureReasons.CONNECT_TIMEOUT)]
  [Arguments(SocketError.HostNotFound, DatastoreFailureReasons.HOST_UNREACHABLE)]
  [Arguments(SocketError.TryAgain, DatastoreFailureReasons.HOST_UNREACHABLE)]
  [Arguments(SocketError.NoData, DatastoreFailureReasons.HOST_UNREACHABLE)]
  [Arguments(SocketError.HostUnreachable, DatastoreFailureReasons.HOST_UNREACHABLE)]
  [Arguments(SocketError.NetworkUnreachable, DatastoreFailureReasons.HOST_UNREACHABLE)]
  [Arguments(SocketError.ConnectionReset, DatastoreFailureReasons.CONNECTION_LOST)]
  [Arguments(SocketError.SocketError, DatastoreFailureReasons.CONNECTION_LOST)]
  [Arguments(SocketError.HostDown, DatastoreFailureReasons.CONNECTION_LOST)]
  [Arguments(SocketError.TooManyOpenSockets, DatastoreFailureReasons.CONNECTION_LOST)]
  [Arguments(SocketError.TypeNotFound, DatastoreFailureReasons.CONNECTION_LOST)]
  [Arguments(SocketError.NoRecovery, DatastoreFailureReasons.CONNECTION_LOST)]
  [Arguments(SocketError.OperationAborted, DatastoreFailureReasons.CONNECTION_LOST)]
  public async Task ASocketErrorUnderTheDriversException_NamesItsReasonAsync(SocketError error, string reason) {
    var failure = FakeDbException.WithSqlState(null, message: "failed to connect", inner: new SocketException((int)error));

    await Assert.That(DatastoreFailureReasons.Of(failure)).IsEqualTo(reason);
  }

  [Test]
  public async Task ATimeout_IsAConnectTimeout_UnlessThePoolSaysItIsExhaustedAsync() {
    await Assert.That(DatastoreFailureReasons.Of(new TimeoutException())).IsEqualTo(DatastoreFailureReasons.CONNECT_TIMEOUT);
    await Assert.That(DatastoreFailureReasons.Of(new OperationCanceledException())).IsEqualTo(DatastoreFailureReasons.CONNECT_TIMEOUT);
    await Assert.That(DatastoreFailureReasons.Of(FakeDbException.WithSqlState(null, inner: new TimeoutException())))
      .IsEqualTo(DatastoreFailureReasons.CONNECT_TIMEOUT);
    await Assert.That(DatastoreFailureReasons.Of(FakeDbException.WithSqlState(null,
      message: "The connection pool has been exhausted, either raise 'Max Pool Size'", inner: new TimeoutException())))
      .IsEqualTo(DatastoreFailureReasons.POOL_EXHAUSTED);
  }

  [Test]
  public async Task ALostStream_IsALostConnection_AndASocketErrorInsideItSaysMoreAsync() {
    await Assert.That(DatastoreFailureReasons.Of(new IOException("read past the end"))).IsEqualTo(DatastoreFailureReasons.CONNECTION_LOST);
    await Assert.That(DatastoreFailureReasons.Of(new IOException("wrapped", new SocketException((int)SocketError.ConnectionRefused))))
      .IsEqualTo(DatastoreFailureReasons.CONNECTION_REFUSED);
  }

  [Test]
  public async Task AnythingElse_IsOther_AndNoReasonIsOutsideTheSetAsync() {
    await Assert.That(DatastoreFailureReasons.Of(new InvalidOperationException("a name or a host that must not become a tag")))
      .IsEqualTo(DatastoreFailureReasons.OTHER);
    await Assert.That(DatastoreFailureReasons.All).Count().IsEqualTo(9);
    await Assert.That(DatastoreFailureReasons.All).DoesNotContain(DatastoreFailureReasons.NONE);
    await Assert.That(() => DatastoreFailureReasons.Of(null!)).Throws<ArgumentNullException>();
  }

  /// <summary>Only what a busy datastore never looks like is acted on at once.</summary>
  [Test]
  public async Task OnlyProofThatNothingCanBeReached_IsConclusiveAsync() {
    await Assert.That(DatastoreFailureReasons.All.Where(DatastoreFailureReasons.IsConclusive)).IsEquivalentTo([
      DatastoreFailureReasons.CONNECTION_REFUSED, DatastoreFailureReasons.HOST_UNREACHABLE, DatastoreFailureReasons.SERVER_SHUTTING_DOWN,
    ]);
  }
}
