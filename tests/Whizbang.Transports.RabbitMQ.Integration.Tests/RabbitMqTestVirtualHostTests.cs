// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Transports.RabbitMQ.Integration.Tests;

/// <summary>
/// The test helper that gives a test a virtual host of its own on the shared broker. The broker's management API can
/// answer a transient 500 while it is busy (several suites creating and deleting virtual hosts at once), and the write
/// may have happened anyway. So a 5xx is never trusted, either way: the helper reads the virtual host back and acts on
/// what the broker holds (#3141). These run against a scripted management API, so no broker is needed.
/// </summary>
/// <code-under-test>tests/Whizbang.Transports.RabbitMQ.Integration.Tests/RabbitMqTestVirtualHost.cs</code-under-test>
public class RabbitMqTestVirtualHostTests {
  private const string NAME = "whizbang-test-vhost";
  private const string VHOST = "/api/vhosts/" + NAME;
  private const string PERMISSIONS = "/api/permissions/" + NAME + "/guest";
  private static readonly Uri _broker = new("amqp://guest:guest@localhost:5672/");

  [Test]
  public async Task Create_AnswersSuccess_CreatesAndGrantsAsync() {
    var api = new ScriptedManagementApi()
      .On(HttpMethod.Put, VHOST, HttpStatusCode.Created)
      .On(HttpMethod.Put, PERMISSIONS, HttpStatusCode.Created);

    await using var host = await _createAsync(api);

    await Assert.That(host.ConnectionString).EndsWith("/" + NAME);
    await Assert.That(api.Requests).IsEquivalentTo(["PUT " + VHOST, "PUT " + PERMISSIONS]);
  }

  [Test]
  public async Task Create_A500ButTheVirtualHostExists_IsCreatedWithoutAnotherWriteAsync() {
    var api = new ScriptedManagementApi()
      .On(HttpMethod.Put, VHOST, HttpStatusCode.InternalServerError)
      .On(HttpMethod.Get, VHOST, HttpStatusCode.OK)
      .On(HttpMethod.Put, PERMISSIONS, HttpStatusCode.NoContent);

    await using var host = await _createAsync(api);

    await Assert.That(api.Requests).IsEquivalentTo(["PUT " + VHOST, "GET " + VHOST, "PUT " + PERMISSIONS])
      .Because("the broker made the virtual host despite the 500, so it is not written again");
  }

  [Test]
  public async Task Create_A500AndTheVirtualHostIsAbsent_IsWrittenAgainAsync() {
    var api = new ScriptedManagementApi()
      .On(HttpMethod.Put, VHOST, HttpStatusCode.InternalServerError, HttpStatusCode.Created)
      .On(HttpMethod.Get, VHOST, HttpStatusCode.NotFound)
      .On(HttpMethod.Put, PERMISSIONS, HttpStatusCode.Created);

    await using var host = await _createAsync(api);

    await Assert.That(api.Requests).IsEquivalentTo(["PUT " + VHOST, "GET " + VHOST, "PUT " + VHOST, "PUT " + PERMISSIONS]);
  }

  [Test]
  public async Task Create_A500OnTheGrantButItIsInPlace_IsGrantedWithoutAnotherWriteAsync() {
    var api = new ScriptedManagementApi()
      .On(HttpMethod.Put, VHOST, HttpStatusCode.Created)
      .On(HttpMethod.Put, PERMISSIONS, HttpStatusCode.InternalServerError)
      .On(HttpMethod.Get, PERMISSIONS, HttpStatusCode.OK);

    await using var host = await _createAsync(api);

    await Assert.That(api.Requests).IsEquivalentTo(["PUT " + VHOST, "PUT " + PERMISSIONS, "GET " + PERMISSIONS]);
  }

  [Test]
  public async Task Create_A500OnEveryAttempt_FailsNamingTheVirtualHostAndTheBrokersAnswerAsync() {
    var api = new ScriptedManagementApi()
      .On(HttpMethod.Put, VHOST, HttpStatusCode.InternalServerError)
      .On(HttpMethod.Get, VHOST, HttpStatusCode.NotFound);
    api.Body = "broker busy";

    var failure = await Assert.That(async () => await _createAsync(api)).Throws<InvalidOperationException>();

    await Assert.That(failure!.Message).Contains(NAME);
    await Assert.That(failure.Message).Contains("500");
    await Assert.That(failure.Message).Contains("broker busy");
    await Assert.That(api.Requests.Count(r => r == "PUT " + VHOST)).IsEqualTo(RabbitMqTestVirtualHost.MAX_ATTEMPTS)
      .Because("the attempts are bounded");
    await Assert.That(api.Disposed).IsTrue().Because("a failed create releases its client");
  }

  [Test]
  public async Task Create_AClientError_FailsAtOnceWithoutRetryingAsync() {
    var api = new ScriptedManagementApi()
      .On(HttpMethod.Put, VHOST, HttpStatusCode.Unauthorized);

    var failure = await Assert.That(async () => await _createAsync(api)).Throws<InvalidOperationException>();

    await Assert.That(failure!.Message).Contains("401");
    await Assert.That(api.Requests).IsEquivalentTo(["PUT " + VHOST])
      .Because("only a 5xx can be a transient answer to a write that happened");
  }

  [Test]
  public async Task Dispose_A500ButTheVirtualHostIsGone_LogsNothingAsync() {
    var log = new StringWriter();
    var api = new ScriptedManagementApi()
      .On(HttpMethod.Put, VHOST, HttpStatusCode.Created)
      .On(HttpMethod.Put, PERMISSIONS, HttpStatusCode.Created)
      .On(HttpMethod.Delete, VHOST, HttpStatusCode.InternalServerError)
      .On(HttpMethod.Get, VHOST, HttpStatusCode.NotFound);

    await (await _createAsync(api, log)).DisposeAsync();

    await Assert.That(log.ToString()).IsEmpty().Because("the broker deleted it despite the 500");
    await Assert.That(api.Requests.Count(r => r == "DELETE " + VHOST)).IsEqualTo(1);
  }

  [Test]
  public async Task Dispose_A500AndTheVirtualHostIsStillThere_IsDeletedAgainAsync() {
    var log = new StringWriter();
    var api = new ScriptedManagementApi()
      .On(HttpMethod.Put, VHOST, HttpStatusCode.Created)
      .On(HttpMethod.Put, PERMISSIONS, HttpStatusCode.Created)
      .On(HttpMethod.Delete, VHOST, HttpStatusCode.InternalServerError, HttpStatusCode.NoContent)
      .On(HttpMethod.Get, VHOST, HttpStatusCode.OK);

    await (await _createAsync(api, log)).DisposeAsync();

    await Assert.That(log.ToString()).IsEmpty();
    await Assert.That(api.Requests.Count(r => r == "DELETE " + VHOST)).IsEqualTo(2);
  }

  [Test]
  public async Task Dispose_A500OnEveryAttempt_LogsTheVirtualHostAndTheBrokersAnswer_WithoutThrowingAsync() {
    var log = new StringWriter();
    var api = new ScriptedManagementApi()
      .On(HttpMethod.Put, VHOST, HttpStatusCode.Created)
      .On(HttpMethod.Put, PERMISSIONS, HttpStatusCode.Created)
      .On(HttpMethod.Delete, VHOST, HttpStatusCode.InternalServerError)
      .On(HttpMethod.Get, VHOST, HttpStatusCode.OK);
    api.Body = "broker busy";

    await (await _createAsync(api, log)).DisposeAsync();

    await Assert.That(log.ToString()).Contains(NAME);
    await Assert.That(log.ToString()).Contains("broker busy");
    await Assert.That(api.Requests.Count(r => r == "DELETE " + VHOST)).IsEqualTo(RabbitMqTestVirtualHost.MAX_ATTEMPTS);
    await Assert.That(api.Disposed).IsTrue();
  }

  [Test]
  public async Task Dispose_TheBrokerDoesNotAnswerInTime_LogsTheVirtualHost_WithoutThrowingAsync() {
    var log = new StringWriter();
    var api = new ScriptedManagementApi()
      .On(HttpMethod.Put, VHOST, HttpStatusCode.Created)
      .On(HttpMethod.Put, PERMISSIONS, HttpStatusCode.Created);
    var host = await _createAsync(api, log);
    // What HttpClient throws when its own timeout ends a request.
    api.Failure = new TaskCanceledException("timed out", new TimeoutException());

    await host.DisposeAsync();

    await Assert.That(log.ToString()).Contains(NAME);
    await Assert.That(log.ToString()).Contains("left on the broker");
    await Assert.That(api.Disposed).IsTrue();
  }

  private static Task<RabbitMqTestVirtualHost> _createAsync(ScriptedManagementApi api, TextWriter? log = null) =>
    RabbitMqTestVirtualHost.CreateAsync(
      new HttpClient(api) { BaseAddress = new Uri("http://localhost:15672") }, _broker, NAME, CancellationToken.None, log);

  /// <summary>
  /// A management API that answers each method and path with its scripted statuses in turn, repeating the last, and
  /// records every request it was sent. Deleting the virtual host succeeds unless a test scripts otherwise.
  /// </summary>
  private sealed class ScriptedManagementApi : HttpMessageHandler {
    private readonly Dictionary<string, Queue<HttpStatusCode>> _script = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HttpStatusCode> _last = new(StringComparer.Ordinal);

    // A test about creating ends by disposing the host, which deletes it; a test about deleting scripts its own answer.
    public ScriptedManagementApi() => On(HttpMethod.Delete, VHOST, HttpStatusCode.NoContent);

    public List<string> Requests { get; } = [];

    public string Body { get; set; } = "";

    public Exception? Failure { get; set; }

    public bool Disposed { get; private set; }

    public ScriptedManagementApi On(HttpMethod method, string path, params HttpStatusCode[] statuses) {
      _script[$"{method.Method} {path}"] = new Queue<HttpStatusCode>(statuses);
      return this;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
      var key = $"{request.Method.Method} {request.RequestUri!.AbsolutePath}";
      Requests.Add(key);
      if (Failure is not null) {
        throw Failure;
      }
      if (!_script.TryGetValue(key, out var statuses)) {
        throw new InvalidOperationException($"Unscripted request {key}");
      }
      var status = statuses.Count > 0 ? statuses.Dequeue() : _last[key];
      _last[key] = status;
      return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(Body) });
    }

    protected override void Dispose(bool disposing) {
      Disposed = true;
      base.Dispose(disposing);
    }
  }
}
