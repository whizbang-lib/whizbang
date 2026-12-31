// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Testing.Containers;

/// <summary>
/// A RabbitMQ virtual host of a test fixture's own, deleted with every queue and exchange in it when the fixture is
/// disposed (#2973).
/// </summary>
/// <remarks>
/// <para>
/// A shared broker outlives every test process. What a suite declares on the default virtual host stays there: its
/// durable queues collect what later suites publish, and a broadcast reaches every queue any suite ever bound. On a
/// virtual host of its own, nothing a fixture sends or declares reaches another one.
/// </para>
/// <para>
/// A run that is killed never disposes. The first virtual host a process creates on a broker therefore first removes the
/// ones earlier runs left: named by this type, older than <see cref="RabbitMqTestVirtualHostOptions.StaleAfter"/>, and with
/// no connection open. A virtual host with any other name is never touched.
/// </para>
/// </remarks>
/// <docs>contributors/testing/test-infrastructure</docs>
/// <tests>tests/Whizbang.Testing.Tests/Containers/RabbitMqTestVirtualHostTests.cs</tests>
/// <tests>tests/Whizbang.Transports.RabbitMQ.Integration.Tests/Containers/RabbitMqTestVirtualHostIntegrationTests.cs</tests>
public sealed partial class RabbitMqTestVirtualHost : IAsyncDisposable {
  /// <summary>How every virtual host this type creates is named; only such a one is ever removed as a leftover.</summary>
  public const string NAME_PREFIX = "whizbang-test-";

  /// <summary>The most times a write the broker answered with a 5xx is confirmed and made again.</summary>
  internal const int MAX_ATTEMPTS = 3;

  /// <summary>How a virtual host's creation time is written into its name.</summary>
  private const string STAMP_FORMAT = "yyyyMMddHHmmss";

  private const string DEFAULT_VIRTUAL_HOST = "/";

  /// <summary>The brokers whose leftovers this process has already removed, by management address.</summary>
  private static readonly ConcurrentDictionary<Uri, bool> _cleared = new();

  private readonly HttpClient _management;
  private readonly TextWriter _log;

  private RabbitMqTestVirtualHost(HttpClient management, string name, string connectionString, TextWriter log) {
    _management = management;
    Name = name;
    _log = log;
    ConnectionString = connectionString;
  }

  /// <summary>The virtual host's name; <c>/</c> for a fixture that opted out.</summary>
  /// <tests>tests/Whizbang.Testing.Tests/Containers/RabbitMqTestVirtualHostTests.cs:Create_NamesTheHostByPurposeAndCreationTimeAsync</tests>
  public string Name { get; }

  /// <summary>The connection string to the virtual host, with the broker's address and credentials.</summary>
  /// <tests>tests/Whizbang.Testing.Tests/Containers/RabbitMqTestVirtualHostTests.cs:Create_AnswersSuccess_CreatesAndGrantsAsync</tests>
  public string ConnectionString { get; }

  /// <summary>
  /// Creates a virtual host and grants the broker's user everything in it. A failure is fatal: a fixture that fell back to
  /// the default virtual host would share it with every other suite.
  /// </summary>
  /// <param name="managementApi">The broker's management API address.</param>
  /// <param name="broker">The broker's connection string, with the credentials both use.</param>
  /// <param name="purpose">What the fixture tests, in lowercase letters, digits and hyphens; part of the name.</param>
  /// <param name="options">The opt-out and the leftover age; null for the defaults.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The virtual host; disposing it deletes it.</returns>
  /// <tests>tests/Whizbang.Transports.RabbitMQ.Integration.Tests/Containers/RabbitMqTestVirtualHostIntegrationTests.cs:Dispose_DeletesTheHostWithEverythingInItAsync</tests>
  public static async Task<RabbitMqTestVirtualHost> CreateAsync(
      Uri managementApi, Uri broker, string purpose, RabbitMqTestVirtualHostOptions? options = null,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(managementApi);
    ArgumentNullException.ThrowIfNull(broker);
    return await CreateAsync(_client(managementApi, broker), broker, purpose, options ?? new(),
      firstOnThisBroker: _cleared.TryAdd(managementApi, true), cancellationToken);
  }

  /// <summary>
  /// Removes the virtual hosts earlier runs left on the broker: named by this type, created longer than
  /// <paramref name="staleAfter"/> ago, and with no connection open.
  /// </summary>
  /// <param name="managementApi">The broker's management API address.</param>
  /// <param name="broker">The broker's connection string, with the credentials to use.</param>
  /// <param name="staleAfter">How old a leftover must be.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The names of the virtual hosts it removed.</returns>
  /// <tests>tests/Whizbang.Transports.RabbitMQ.Integration.Tests/Containers/RabbitMqTestVirtualHostIntegrationTests.cs:RemoveAbandoned_RemovesAKilledRunsHostAndKeepsTheOthersAsync</tests>
  public static async Task<IReadOnlyList<string>> RemoveAbandonedAsync(
      Uri managementApi, Uri broker, TimeSpan staleAfter, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(managementApi);
    ArgumentNullException.ThrowIfNull(broker);
    using var management = _client(managementApi, broker);
    return await RemoveAbandonedAsync(management, staleAfter, TimeProvider.System, Console.Out, cancellationToken);
  }

  /// <summary>The same as the public creation, through <paramref name="management"/>, which the virtual host then owns and
  /// disposes.</summary>
  internal static async Task<RabbitMqTestVirtualHost> CreateAsync(
      HttpClient management, Uri broker, string purpose, RabbitMqTestVirtualHostOptions options, bool firstOnThisBroker,
      CancellationToken cancellationToken) {
    try {
      if (options.UseDefaultVirtualHost) {
        return new RabbitMqTestVirtualHost(management, DEFAULT_VIRTUAL_HOST, broker.ToString(), options.Log);
      }
      if (!_purpose().IsMatch(purpose)) {
        throw new ArgumentException($"'{purpose}' must be lowercase letters, digits and hyphens.", nameof(purpose));
      }
      if (firstOnThisBroker) {
        _ = await RemoveAbandonedAsync(management, options.StaleAfter, options.Clock, options.Log, cancellationToken);
      }
      var stamp = options.Clock.GetUtcNow().ToString(STAMP_FORMAT, CultureInfo.InvariantCulture);
      var name = $"{NAME_PREFIX}{purpose}-{stamp}-{TrackedGuid.New().Value:N}";
      var path = Uri.EscapeDataString(name);
      var user = Uri.EscapeDataString(Uri.UnescapeDataString(broker.UserInfo.Split(':')[0]));
      var vhost = $"/api/vhosts/{path}";
      var created = await _writeConfirmedAsync(management, () => management.PutAsync(vhost, content: null, cancellationToken),
        vhost, wantPresent: true, cancellationToken);
      if (created is not null) {
        throw new InvalidOperationException($"Creating virtual host {name} failed: {created}");
      }
      var grant = $"/api/permissions/{path}/{user}";
      var granted = await _writeConfirmedAsync(management, () => management.PutAsync(grant, _everything(), cancellationToken),
        grant, wantPresent: true, cancellationToken);
      if (granted is not null) {
        throw new InvalidOperationException($"Granting the broker's user everything in virtual host {name} failed: {granted}");
      }
      return new RabbitMqTestVirtualHost(management, name, new UriBuilder(broker) { Path = "/" + path }.Uri.ToString(), options.Log);
    } catch {
      management.Dispose();
      throw;
    }
  }

  /// <summary>The same as the public removal, through <paramref name="management"/>. A broker that cannot be asked, or a
  /// leftover that cannot be deleted, is written to <paramref name="log"/> and never fails the run that asked.</summary>
  internal static async Task<IReadOnlyList<string>> RemoveAbandonedAsync(
      HttpClient management, TimeSpan staleAfter, TimeProvider timeProvider, TextWriter log, CancellationToken cancellationToken) {
    var removed = new List<string>();
    try {
      using var answer = await management.GetAsync("/api/vhosts", cancellationToken);
      using var hosts = await _readAsync(answer, cancellationToken);
      var before = timeProvider.GetUtcNow() - staleAfter;
      foreach (var name in hosts.RootElement.EnumerateArray().Select(host => host.GetProperty("name").GetString()!)) {
        if (_createdAt(name) is not { } created || created >= before) {
          continue;
        }
        var vhost = $"/api/vhosts/{Uri.EscapeDataString(name)}";
        if (!await _isIdleAsync(management, vhost, cancellationToken)) {
          continue;
        }
        if (await _deleteAsync(management, vhost, cancellationToken) is { } failure) {
          await log.WriteLineAsync($"[RabbitMqTestVirtualHost] Deleting abandoned virtual host {name} failed: {failure}".AsMemory(), cancellationToken);
          continue;
        }
        await log.WriteLineAsync($"[RabbitMqTestVirtualHost] Deleted virtual host {name}, left by an earlier run".AsMemory(), cancellationToken);
        removed.Add(name);
      }
    } catch (Exception ex) when (_brokerDidNotAnswer(ex, cancellationToken)) {
      await log.WriteLineAsync($"[RabbitMqTestVirtualHost] Removing abandoned virtual hosts stopped: {ex.Message}".AsMemory(), cancellationToken);
    }
    return removed;
  }

  /// <summary>When this type created the virtual host; null for any name that is not one of its own.</summary>
  private static DateTimeOffset? _createdAt(string name) =>
    _ownName().Match(name) is { Success: true } own
      && DateTimeOffset.TryParseExact(own.Groups[1].Value, STAMP_FORMAT, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal, out var created)
      ? created
      : null;

  [GeneratedRegex("^[a-z0-9-]+$")]
  private static partial Regex _purpose();

  [GeneratedRegex("^" + NAME_PREFIX + @"[a-z0-9-]+-(\d{14})-[0-9a-f]{32}$")]
  private static partial Regex _ownName();

  /// <summary>Whether the virtual host has no connection open; one that is gone meanwhile (another run removed it) is not
  /// this run's to delete.</summary>
  private static async Task<bool> _isIdleAsync(HttpClient management, string vhost, CancellationToken cancellationToken) {
    using var answer = await management.GetAsync(vhost + "/connections", cancellationToken);
    if (answer.StatusCode == HttpStatusCode.NotFound) {
      return false;
    }
    using var connections = await _readAsync(answer, cancellationToken);
    return connections.RootElement.GetArrayLength() == 0;
  }

  private static async Task<JsonDocument> _readAsync(HttpResponseMessage answer, CancellationToken cancellationToken) {
    _ = answer.EnsureSuccessStatusCode();
    return JsonDocument.Parse(await answer.Content.ReadAsStringAsync(cancellationToken));
  }

  /// <summary>Deletes the virtual host. A failure is written with the host's name and the broker's answer, so a leftover
  /// is traceable; it is not thrown, so disposing never masks the result of the test that just ran.</summary>
  public async ValueTask DisposeAsync() {
    try {
      if (Name == DEFAULT_VIRTUAL_HOST) {
        return;
      }
      if (await _deleteAsync(_management, $"/api/vhosts/{Uri.EscapeDataString(Name)}", CancellationToken.None) is { } deleted) {
        await _log.WriteLineAsync($"[RabbitMqTestVirtualHost] Deleting virtual host {Name} failed: {deleted}; it is left on the broker");
      }
    } catch (Exception ex) when (_brokerDidNotAnswer(ex, CancellationToken.None)) {
      await _log.WriteLineAsync($"[RabbitMqTestVirtualHost] Deleting virtual host {Name} failed ({ex.Message}); it is left on the broker");
    } finally {
      _management.Dispose();
    }
  }

  /// <summary>Whether <paramref name="failure"/> is a broker that cannot be reached or does not answer in time. The client's
  /// own timeout is a <see cref="TaskCanceledException"/>, as the caller's cancellation is, which is not the broker's.</summary>
  private static bool _brokerDidNotAnswer(Exception failure, CancellationToken caller) =>
    failure is HttpRequestException || (failure is TaskCanceledException && !caller.IsCancellationRequested);

  /// <summary>Deletes the virtual host at <paramref name="vhost"/>; null on success, otherwise the broker's answer.</summary>
  private static Task<string?> _deleteAsync(HttpClient management, string vhost, CancellationToken cancellationToken) =>
    _writeConfirmedAsync(management, () => management.DeleteAsync(vhost, cancellationToken), vhost, wantPresent: false, cancellationToken);

  private static HttpClient _client(Uri managementApi, Uri broker) {
    var management = new HttpClient { BaseAddress = managementApi };
    management.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
      Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.UnescapeDataString(broker.UserInfo))));
    return management;
  }

  // The management API can answer a 5xx while it is busy, and the write may have happened anyway (#3141). So a 5xx is
  // never trusted either way: the resource is read back and the write made again only when the broker does not hold the
  // wanted result. Nothing waits between attempts: each decision is made on what the broker holds when it is read, not on
  // how long has passed. Any other failure is final at once. Null on success; otherwise the broker's last answer.
  private static async Task<string?> _writeConfirmedAsync(
      HttpClient management, Func<Task<HttpResponseMessage>> write, string readBack, bool wantPresent,
      CancellationToken cancellationToken) {
    var last = "";
    for (var attempt = 1; attempt <= MAX_ATTEMPTS; attempt++) {
      using var answer = await write();
      if (answer.IsSuccessStatusCode || (!wantPresent && answer.StatusCode == HttpStatusCode.NotFound)) {
        return null;
      }
      last = $"{(int)answer.StatusCode} {answer.ReasonPhrase}: {await answer.Content.ReadAsStringAsync(cancellationToken)}";
      if ((int)answer.StatusCode < 500) {
        return last;
      }
      using var held = await management.GetAsync(readBack, cancellationToken);
      if (held.IsSuccessStatusCode == wantPresent && (held.IsSuccessStatusCode || held.StatusCode == HttpStatusCode.NotFound)) {
        return null;
      }
    }
    return $"{last} (after {MAX_ATTEMPTS} attempts)";
  }

  private static StringContent _everything() =>
    new("""{"configure":".*","write":".*","read":".*"}""", Encoding.UTF8, "application/json");
}
