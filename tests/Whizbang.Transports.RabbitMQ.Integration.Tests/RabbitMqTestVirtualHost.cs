// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Whizbang.Testing.Containers;

namespace Whizbang.Transports.RabbitMQ.Integration.Tests;

/// <summary>
/// A virtual host of a test's own on the shared broker, deleted with every queue and exchange in it when the test is done.
/// The shared container outlives every test process, so what a test declares on the default virtual host stays there:
/// a durable queue bound to a broker-wide topic keeps collecting what later tests broadcast on it, and a broadcast reaches
/// every queue other suites bound there. A test that broadcasts on a broker-wide topic (the operating-mode control
/// topic's fleet requests reach every service) runs here, so nothing it sends or declares reaches another suite.
/// </summary>
internal sealed class RabbitMqTestVirtualHost : IAsyncDisposable {
  /// <summary>The most times a write the broker answered with a 5xx is confirmed and made again.</summary>
  internal const int MAX_ATTEMPTS = 3;

  private readonly HttpClient _management;
  private readonly string _name;
  private readonly TextWriter _log;

  private RabbitMqTestVirtualHost(HttpClient management, string name, string connectionString, TextWriter log) {
    _management = management;
    _name = name;
    _log = log;
    ConnectionString = connectionString;
  }

  /// <summary>The connection string to the virtual host, with the shared broker's address and credentials.</summary>
  public string ConnectionString { get; }

  /// <summary>Creates the virtual host and grants the broker's user everything in it. A failure is fatal: a test that
  /// fell back to the default virtual host would broadcast to every other suite.</summary>
  public static async Task<RabbitMqTestVirtualHost> CreateAsync(string name, CancellationToken cancellationToken) {
    var broker = new Uri(SharedRabbitMqContainer.ConnectionString);
    var management = new HttpClient { BaseAddress = SharedRabbitMqContainer.ManagementApiUri };
    management.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
      Convert.ToBase64String(Encoding.ASCII.GetBytes(Uri.UnescapeDataString(broker.UserInfo))));
    return await CreateAsync(management, broker, name, cancellationToken);
  }

  /// <summary>The same, through <paramref name="management"/>, which the virtual host then owns and disposes; what
  /// disposing could not delete is written to <paramref name="log"/> (the console unless given).</summary>
  internal static async Task<RabbitMqTestVirtualHost> CreateAsync(
      HttpClient management, Uri broker, string name, CancellationToken cancellationToken, TextWriter? log = null) {
    try {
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
      return new RabbitMqTestVirtualHost(management, name, new UriBuilder(broker) { Path = "/" + path }.Uri.ToString(), log ?? Console.Out);
    } catch {
      management.Dispose();
      throw;
    }
  }

  /// <summary>Deletes the virtual host. A failure is written with the host's name and the broker's answer, so a leftover
  /// is traceable; it is not thrown, so disposing never masks the result of the test that just ran.</summary>
  public async ValueTask DisposeAsync() {
    try {
      var vhost = $"/api/vhosts/{Uri.EscapeDataString(_name)}";
      var deleted = await _writeConfirmedAsync(_management, () => _management.DeleteAsync(vhost), vhost, wantPresent: false,
        CancellationToken.None);
      if (deleted is not null) {
        await _log.WriteLineAsync($"[RabbitMqTestVirtualHost] Deleting virtual host {_name} failed: {deleted}; it is left on the broker");
      }
    } catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) {
      // The client's own timeout surfaces as TaskCanceledException, not HttpRequestException; no caller's token is passed.
      await _log.WriteLineAsync($"[RabbitMqTestVirtualHost] Deleting virtual host {_name} failed ({ex.Message}); it is left on the broker");
    } finally {
      _management.Dispose();
    }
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
