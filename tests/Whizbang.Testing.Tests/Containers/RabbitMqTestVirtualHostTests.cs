// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Testing.Containers;

namespace Whizbang.Testing.Tests.Containers;

/// <summary>
/// A test fixture's own virtual host on a shared broker (#2973), and the removal of the ones a killed run left. The broker's management API can
/// answer a transient 500 while it is busy (several suites creating and deleting virtual hosts at once), and the write
/// may have happened anyway. So a 5xx is never trusted, either way: the helper reads the virtual host back and acts on
/// what the broker holds (#3141). These run against a scripted management API, so no broker is needed.
/// </summary>
/// <code-under-test>src/Whizbang.Testing/Containers/RabbitMqTestVirtualHost.cs</code-under-test>
public class RabbitMqTestVirtualHostTests {
  // The scripted API reads each request with the created host's own unique part taken off (ScriptedManagementApi), so the
  // scripts name it by its fixed one.
  private const string PURPOSE = "vhost";
  private const string NAME = "whizbang-test-vhost";
  private const string VHOST = "/api/vhosts/" + NAME;
  private const string PERMISSIONS = "/api/permissions/" + NAME + "/guest";
  private const string HOSTS = "/api/vhosts";
  private static readonly DateTimeOffset _now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
  private static readonly Uri _broker = new("amqp://guest:guest@localhost:5672/");

  [Test]
  public async Task Create_AnswersSuccess_CreatesAndGrantsAsync() {
    var api = new ScriptedManagementApi()
      .On(HttpMethod.Put, VHOST, HttpStatusCode.Created)
      .On(HttpMethod.Put, PERMISSIONS, HttpStatusCode.Created);

    await using var host = await _createAsync(api);

    await Assert.That(host.ConnectionString).EndsWith("/" + host.Name);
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
  public async Task Create_AGrantTheBrokerRefuses_FailsNamingTheVirtualHostAsync() {
    var api = new ScriptedManagementApi()
      .On(HttpMethod.Put, VHOST, HttpStatusCode.Created)
      .On(HttpMethod.Put, PERMISSIONS, HttpStatusCode.Forbidden);

    var failure = await Assert.That(async () => await _createAsync(api)).Throws<InvalidOperationException>();

    await Assert.That(failure!.Message).Contains(NAME).And.Contains("403");
    await Assert.That(api.Disposed).IsTrue();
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
  public async Task Create_NamesTheHostByPurposeAndCreationTimeAsync() {
    await using var first = await _createAsync(_creates());
    await using var second = await _createAsync(_creates());

    await Assert.That(first.Name).StartsWith(RabbitMqTestVirtualHost.NAME_PREFIX + "vhost-20261230120000-");
    await Assert.That(second.Name).IsNotEqualTo(first.Name);
  }

  [Test]
  [Arguments("")]
  [Arguments("Upper")]
  [Arguments("a/b")]
  public async Task Create_APurposeThatCannotBePartOfTheName_IsRefusedAsync(string purpose) {
    var api = _creates();

    await Assert.That(async () => await _createAsync(api, purpose: purpose)).Throws<ArgumentException>();

    await Assert.That(api.Requests).IsEmpty();
    await Assert.That(api.Disposed).IsTrue();
  }

  [Test]
  public async Task OptOut_UsesTheDefaultVirtualHostAndTouchesNothingAsync() {
    var api = new ScriptedManagementApi();

    var host = await _createAsync(api, options: new() { UseDefaultVirtualHost = true }, first: true);
    await host.DisposeAsync();

    await Assert.That(host.Name).IsEqualTo("/");
    await Assert.That(host.ConnectionString).IsEqualTo(_broker.ToString());
    await Assert.That(api.Requests).IsEmpty().Because("the default virtual host is not the fixture's to delete");
    await Assert.That(api.Disposed).IsTrue();
  }

  [Test]
  public async Task Create_FirstOnABroker_RemovesWhatAKilledRunLeftAsync() {
    var left = _name(_now.AddHours(-7));
    var api = _creates()
      .On(HttpMethod.Get, HOSTS, HttpStatusCode.OK).Answers(HOSTS, _hosts(left))
      .On(HttpMethod.Get, $"{HOSTS}/{left}/connections", HttpStatusCode.OK).Answers($"{HOSTS}/{left}/connections", "[]")
      .On(HttpMethod.Delete, $"{HOSTS}/{left}", HttpStatusCode.NoContent);

    await using var host = await _createAsync(api, first: true);

    await Assert.That(api.Requests).Contains($"DELETE {HOSTS}/{left}");
  }

  /// <summary>The one safety rule: only this type's own names, only past the age, only with nothing connected.</summary>
  [Test]
  public async Task RemoveAbandoned_DeletesOnlyOldIdleHostsOfItsOwnAsync() {
    var abandoned = _name(_now.AddHours(-7));
    var inUse = _name(_now.AddHours(-8));
    var goneMeanwhile = _name(_now.AddHours(-9));
    var recent = _name(_now.AddHours(-5));
    var log = new StringWriter();
    var api = new ScriptedManagementApi()
      .On(HttpMethod.Get, HOSTS, HttpStatusCode.OK)
      .Answers(HOSTS, _hosts("/", "orders", "whizbang-test-by-hand", "x" + abandoned, abandoned + "x",
        "whizbang-test-vhost-20269999999999-" + new string('0', 32), inUse, goneMeanwhile, recent, abandoned))
      .On(HttpMethod.Get, $"{HOSTS}/{abandoned}/connections", HttpStatusCode.OK).Answers($"{HOSTS}/{abandoned}/connections", "[]")
      .On(HttpMethod.Get, $"{HOSTS}/{inUse}/connections", HttpStatusCode.OK).Answers($"{HOSTS}/{inUse}/connections", """[{"name":"a"}]""")
      .On(HttpMethod.Get, $"{HOSTS}/{goneMeanwhile}/connections", HttpStatusCode.NotFound)
      .On(HttpMethod.Delete, $"{HOSTS}/{abandoned}", HttpStatusCode.NoContent);

    var removed = await _removeAsync(api, log);

    await Assert.That(removed).IsEquivalentTo([abandoned]);
    await Assert.That(api.Requests.Where(r => r.StartsWith("DELETE", StringComparison.Ordinal)))
      .IsEquivalentTo([$"DELETE {HOSTS}/{abandoned}"]);
    await Assert.That(log.ToString()).Contains(abandoned);
  }

  [Test]
  public async Task RemoveAbandoned_AHostThatCannotBeDeleted_IsLoggedAndTheNextOneStillRemovedAsync() {
    var stuck = _name(_now.AddHours(-7));
    var next = _name(_now.AddHours(-8));
    var log = new StringWriter();
    var api = new ScriptedManagementApi()
      .On(HttpMethod.Get, HOSTS, HttpStatusCode.OK).Answers(HOSTS, _hosts(stuck, next))
      .On(HttpMethod.Get, $"{HOSTS}/{stuck}/connections", HttpStatusCode.OK).Answers($"{HOSTS}/{stuck}/connections", "[]")
      .On(HttpMethod.Get, $"{HOSTS}/{next}/connections", HttpStatusCode.OK).Answers($"{HOSTS}/{next}/connections", "[]")
      .On(HttpMethod.Delete, $"{HOSTS}/{stuck}", HttpStatusCode.Forbidden)
      .On(HttpMethod.Delete, $"{HOSTS}/{next}", HttpStatusCode.NoContent);

    await Assert.That(await _removeAsync(api, log)).IsEquivalentTo([next]);
    await Assert.That(log.ToString()).Contains(stuck).And.Contains("403");
  }

  [Test]
  public async Task RemoveAbandoned_ABrokerThatCannotBeAsked_IsLoggedNotThrownAsync() {
    var log = new StringWriter();
    var api = new ScriptedManagementApi().On(HttpMethod.Get, HOSTS, HttpStatusCode.InternalServerError);

    await Assert.That(await _removeAsync(api, log)).IsEmpty();
    await Assert.That(log.ToString()).Contains("500");
  }

  [Test]
  public async Task Dispose_ABrokerThatIsGone_IsLoggedNotThrownAsync() {
    var log = new StringWriter();
    var api = _creates();
    var host = await _createAsync(api, log);
    api.Failure = new HttpRequestException("unreachable");

    await host.DisposeAsync();

    await Assert.That(log.ToString()).Contains(host.Name).And.Contains("unreachable");
  }

  [Test]
  public async Task Dispose_ABrokerThatDoesNotAnswerInTime_IsLoggedNotThrownAsync() {
    var log = new StringWriter();
    var api = _creates();
    var host = await _createAsync(api, log);
    api.Failure = _clientTimeout();

    await host.DisposeAsync();

    await Assert.That(log.ToString()).Contains(host.Name).And.Contains("left on the broker");
    await Assert.That(api.Disposed).IsTrue();
  }

  [Test]
  public async Task RemoveAbandoned_ABrokerThatDoesNotAnswerInTime_IsLoggedNotThrownAsync() {
    var log = new StringWriter();
    var api = new ScriptedManagementApi { Failure = _clientTimeout() };

    await Assert.That(await _removeAsync(api, log)).IsEmpty();
    await Assert.That(log.ToString()).Contains("timed out");
  }

  [Test]
  public async Task RemoveAbandoned_ACallersOwnCancellation_IsThrownAsync() {
    using var canceled = new CancellationTokenSource();
    await canceled.CancelAsync();
    using var management = _client(new ScriptedManagementApi { Failure = new TaskCanceledException("canceled", null, canceled.Token) });

    await Assert.That(async () => await RabbitMqTestVirtualHost.RemoveAbandonedAsync(
      management, TimeSpan.FromHours(6), new FakeTimeProvider(_now), TextWriter.Null, canceled.Token)).Throws<TaskCanceledException>();
  }

  // What HttpClient throws when its own timeout ends a request, rather than the caller's token.
  private static TaskCanceledException _clientTimeout() => new("timed out", new TimeoutException());

  [Test]
  public async Task PublicEntryPoints_RequireTheirAddressesAsync() {
    await Assert.That(async () => await RabbitMqTestVirtualHost.CreateAsync(null!, _broker, PURPOSE)).Throws<ArgumentNullException>();
    await Assert.That(async () => await RabbitMqTestVirtualHost.CreateAsync(_broker, null!, PURPOSE)).Throws<ArgumentNullException>();
    await Assert.That(async () => await RabbitMqTestVirtualHost.RemoveAbandonedAsync(null!, _broker, TimeSpan.Zero)).Throws<ArgumentNullException>();
    await Assert.That(async () => await RabbitMqTestVirtualHost.RemoveAbandonedAsync(_broker, null!, TimeSpan.Zero)).Throws<ArgumentNullException>();
  }

  /// <summary>A management API that creates and deletes this test's own virtual host.</summary>
  private static ScriptedManagementApi _creates() => new ScriptedManagementApi()
    .On(HttpMethod.Put, VHOST, HttpStatusCode.Created)
    .On(HttpMethod.Put, PERMISSIONS, HttpStatusCode.Created);

  /// <summary>The name a fixture's virtual host created at <paramref name="created"/> has.</summary>
  private static string _name(DateTimeOffset created) => $"whizbang-test-left-{created:yyyyMMddHHmmss}-{Guid.NewGuid():N}";

  private static string _hosts(params string[] names) => "[" + string.Join(',', names.Select(n => $$"""{"name":"{{n}}"}""")) + "]";

  private static async Task<IReadOnlyList<string>> _removeAsync(ScriptedManagementApi api, TextWriter log) {
    using var management = _client(api);
    return await RabbitMqTestVirtualHost.RemoveAbandonedAsync(
      management, TimeSpan.FromHours(6), new FakeTimeProvider(_now), log, CancellationToken.None);
  }

  private static HttpClient _client(ScriptedManagementApi api) => new(api) { BaseAddress = new Uri("http://localhost:15672") };

  private static Task<RabbitMqTestVirtualHost> _createAsync(ScriptedManagementApi api, TextWriter? log = null,
      string purpose = PURPOSE, RabbitMqTestVirtualHostOptions? options = null, bool first = false) =>
    RabbitMqTestVirtualHost.CreateAsync(_client(api), _broker, purpose,
      (options ?? new()) with { Clock = new FakeTimeProvider(_now), Log = log ?? TextWriter.Null }, first, CancellationToken.None);

  /// <summary>
  /// A management API that answers each method and path with its scripted statuses in turn, repeating the last, and
  /// records every request it was sent. Deleting the virtual host succeeds unless a test scripts otherwise.
  /// </summary>
  private sealed class ScriptedManagementApi : HttpMessageHandler {
    /// <summary>The creation time and the id a created host's name ends with: <c>-yyyyMMddHHmmss-</c> and 32 digits.</summary>
    private const int UNIQUE_PART_LENGTH = 1 + 14 + 1 + 32;

    private readonly Dictionary<string, Queue<HttpStatusCode>> _script = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HttpStatusCode> _last = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _bodies = new(StringComparer.Ordinal);

    // A test about creating ends by disposing the host, which deletes it; a test about deleting scripts its own answer.
    public ScriptedManagementApi() => On(HttpMethod.Delete, VHOST, HttpStatusCode.NoContent);

    public List<string> Requests { get; } = [];

    public string Body { get; set; } = "";

    /// <summary>What every request fails with, for a broker that is gone or does not answer in time; null when it answers.</summary>
    public Exception? Failure { get; set; }

    public bool Disposed { get; private set; }

    public ScriptedManagementApi On(HttpMethod method, string path, params HttpStatusCode[] statuses) {
      _script[$"{method.Method} {path}"] = new Queue<HttpStatusCode>(statuses);
      return this;
    }

    /// <summary>The body every answer to <paramref name="path"/> carries.</summary>
    public ScriptedManagementApi Answers(string path, string body) {
      _bodies[path] = body;
      return this;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
      if (Failure is not null) {
        throw Failure;
      }
      var path = request.RequestUri!.AbsolutePath;
      if (path.IndexOf(NAME, StringComparison.Ordinal) is var at and >= 0) {
        path = path.Remove(at + NAME.Length, UNIQUE_PART_LENGTH);
      }
      var key = $"{request.Method.Method} {path}";
      Requests.Add(key);
      if (!_script.TryGetValue(key, out var statuses)) {
        throw new InvalidOperationException($"Unscripted request {key}");
      }
      var status = statuses.Count > 0 ? statuses.Dequeue() : _last[key];
      _last[key] = status;
      return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(_bodies.GetValueOrDefault(path, Body)) });
    }

    protected override void Dispose(bool disposing) {
      Disposed = true;
      base.Dispose(disposing);
    }
  }
}
