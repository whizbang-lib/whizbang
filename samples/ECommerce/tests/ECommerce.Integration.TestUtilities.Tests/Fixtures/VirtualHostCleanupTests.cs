// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using ECommerce.Integration.TestUtilities.Fixtures;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace ECommerce.Integration.TestUtilities.Tests.Fixtures;

/// <summary>
/// A fixture's virtual host is deleted when the fixture is disposed, after its test has its result. Whatever the broker
/// does then is logged and never thrown: a broker too busy to answer the delete failed a test whose own checks had
/// passed, and skipped dropping its database. These run against a scripted management API, so no broker is needed.
/// </summary>
/// <code-under-test>samples/ECommerce/tests/ECommerce.Integration.TestUtilities/Fixtures/VirtualHostCleanup.cs</code-under-test>
public sealed class VirtualHostCleanupTests {
  private const string NAME = "lifecycle-a/b";

  [Test]
  public async Task Delete_TheBrokerDoesNotAnswerInTime_IsLoggedAndNotThrownAsync() {
    // The client's own timeout, reached because the broker never answers: nothing here depends on how long it is.
    var log = await _deleteAsync(async token => {
      await Task.Delay(Timeout.InfiniteTimeSpan, token);
      throw new InvalidOperationException("unreachable: the delay ends only by cancellation");
    }, TimeSpan.FromMilliseconds(50));

    await Assert.That(log).Contains(NAME);
    await Assert.That(log).Contains("left on the broker");
  }

  [Test]
  public async Task Delete_TheBrokerCannotBeReached_IsLoggedAndNotThrownAsync() {
    var log = await _deleteAsync(_ => throw new HttpRequestException("connection refused"));

    await Assert.That(log).Contains(NAME);
    await Assert.That(log).Contains("connection refused");
  }

  [Test]
  public async Task Delete_TheBrokerRefuses_LogsItsAnswerAsync() {
    var log = await _deleteAsync(_ => _answer(HttpStatusCode.InternalServerError));

    await Assert.That(log).Contains(NAME);
    await Assert.That(log).Contains("500");
  }

  [Test]
  [Arguments(HttpStatusCode.NoContent)]
  [Arguments(HttpStatusCode.NotFound)]
  public async Task Delete_TheVirtualHostIsGone_LogsNothingAsync(HttpStatusCode status) {
    var log = await _deleteAsync(_ => _answer(status));

    await Assert.That(log).IsEmpty();
  }

  private static Task<HttpResponseMessage> _answer(HttpStatusCode status) => Task.FromResult(new HttpResponseMessage(status));

  private static async Task<string> _deleteAsync(
      Func<CancellationToken, Task<HttpResponseMessage>> broker, TimeSpan? timeout = null) {
    var log = new StringWriter();
    using var api = new ScriptedBroker(broker);
    using var management = new HttpClient(api) { BaseAddress = new Uri("http://localhost:15672") };
    if (timeout is { } limit) {
      management.Timeout = limit;
    }
    await VirtualHostCleanup.DeleteAsync(management, NAME, "TestFixture", log);
    await Assert.That(api.Requested).IsEqualTo("DELETE /api/vhosts/lifecycle-a%2Fb");
    return log.ToString();
  }

  private sealed class ScriptedBroker(Func<CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler {
    public string? Requested { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
      Requested = $"{request.Method.Method} {request.RequestUri!.AbsolutePath}";
      return answer(cancellationToken);
    }
  }
}
