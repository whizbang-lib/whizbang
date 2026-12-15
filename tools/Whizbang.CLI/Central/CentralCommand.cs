// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Whizbang.CLI.Central;

/// <summary>
/// <c>whizbang central</c>: an operator's enrollment of services with the central service (#2852). <c>keygen</c> makes a
/// service's key pair (the private key stays with the service; only the public key is enrolled), <c>enroll</c> registers the
/// public key with its grants through the central service's enrollment endpoint, and <c>revoke</c> revokes a credential.
/// <c>migrate-keys</c> moves every key to the configured key backend in bounded batches through the migration endpoint,
/// or with <c>--dry-run</c> reports what is left (#3065).
/// </summary>
/// <docs>fundamentals/security/central-service#enrollment</docs>
internal static class CentralCommand {
  internal const int EXIT_OK = 0;
  internal const int EXIT_FAILED = 1;

  internal const string HELP = """
    Central service enrollment

    Usage: whizbang central <subcommand> [options]

    Subcommands:
      keygen     Make a service's key pair: the private key (PEM) to --out, the public key (PEM) to standard output
      enroll     Enroll a service's public key with the central service; prints the credential id to configure
      revoke     Revoke a credential: no new token is issued for it
      migrate-keys  Re-wrap every key under the key backend the central service is configured with, in batches,
                 until none is left; data is never touched. --dry-run reports what is left and changes nothing

    Options:
      --out <file>           keygen: where the private key goes (created, never overwritten; readable by its owner only)
      --url <address>        enroll, revoke: the central service's address
      --service <name>       enroll: the service's name
      --public-key <file>    enroll: the public key keygen printed
      --grant <grant>        enroll: a grant (keys:read, keys:create, keys:destroy, keys:describe); repeat for more.
                             None named: read and create
      --credential <id>      revoke: the credential id enroll printed
      --bearer <token>       enroll, revoke, migrate-keys: a bearer token for the operator endpoint's authorization
      --path <route>         enroll, revoke: the enrollment endpoint's route (default /whizbang/central/enrollment);
                             migrate-keys: the migration endpoint's route (default /whizbang/central/key-migration)
      --batch-size <n>       migrate-keys: the most keys one request re-wraps (default 1000)
      --dry-run              migrate-keys: report what is left, change nothing

    Examples:
      whizbang central keygen --out orders.central.pem > orders.central.pub.pem
      whizbang central enroll --url https://central.internal --service orders --public-key orders.central.pub.pem
      whizbang central enroll --url https://central.internal --service eraser --public-key eraser.pub.pem --grant keys:destroy
      whizbang central revoke --url https://central.internal --credential 0193b0a0-0000-7000-8000-000000000001
      whizbang central migrate-keys --url https://central.internal --dry-run
      whizbang central migrate-keys --url https://central.internal --batch-size 5000

    """;

  /// <summary>
  /// Whether the command line is <c>central keygen</c>, whose standard output is the public key alone (so it can be
  /// redirected to a file), so the CLI's banner is not printed.
  /// </summary>
  internal static bool SuppressesBanner(string[] args) =>
    args is [var command, var subcommand, ..] && string.Equals(command, "central", StringComparison.OrdinalIgnoreCase)
    && string.Equals(subcommand, "keygen", StringComparison.OrdinalIgnoreCase);

  /// <summary>Runs the command against the real file system and network.</summary>
  internal static Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken = default) =>
    RunAsync(args, output, error, static () => new SocketsHttpHandler(), _writePrivateKeyAsync, File.ReadAllTextAsync, cancellationToken);

  /// <summary>Runs the command with an injected transport and file access.</summary>
  internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, Func<HttpMessageHandler> createHandler,
      Func<string, string, CancellationToken, Task> writePrivateKey, Func<string, CancellationToken, Task<string>> readFile,
      CancellationToken cancellationToken) {
    if (args.Length == 0 || args[0] is "--help" or "-h") {
      await output.WriteAsync(HELP.AsMemory(), cancellationToken);
      return args.Length == 0 ? EXIT_FAILED : EXIT_OK;
    }
    try {
      return args[0].ToLowerInvariant() switch {
        "keygen" => await _keygenAsync(args, output, writePrivateKey, cancellationToken),
        "enroll" => await _enrollAsync(args, output, createHandler, readFile, cancellationToken),
        "revoke" => await _revokeAsync(args, output, createHandler, cancellationToken),
        "migrate-keys" => await _migrateKeysAsync(args, output, createHandler, cancellationToken),
        _ => throw new ArgumentException($"Unknown central subcommand: {args[0]}"),
      };
    } catch (Exception ex) when (ex is ArgumentException or HttpRequestException or IOException or InvalidOperationException) {
      await error.WriteLineAsync($"whizbang central: {ex.Message}".AsMemory(), cancellationToken);
      await error.WriteLineAsync("Run 'whizbang central --help' for usage.".AsMemory(), cancellationToken);
      return EXIT_FAILED;
    }
  }

  private static async Task<int> _keygenAsync(string[] args, TextWriter output, Func<string, string, CancellationToken, Task> writePrivateKey,
      CancellationToken cancellationToken) {
    var path = _option(args, "--out") ?? throw new ArgumentException("keygen needs --out <file> for the private key.");
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    await writePrivateKey(path, key.ExportPkcs8PrivateKeyPem(), cancellationToken);
    await output.WriteLineAsync(key.ExportSubjectPublicKeyInfoPem().AsMemory(), cancellationToken);
    return EXIT_OK;
  }

  private static async Task<int> _enrollAsync(string[] args, TextWriter output, Func<HttpMessageHandler> createHandler,
      Func<string, CancellationToken, Task<string>> readFile, CancellationToken cancellationToken) {
    var service = _option(args, "--service") ?? throw new ArgumentException("enroll needs --service <name>.");
    var publicKeyPath = _option(args, "--public-key") ?? throw new ArgumentException("enroll needs --public-key <file>.");
    var grants = _options(args, "--grant");
    var publicKey = await readFile(publicKeyPath, cancellationToken);
    var body = _json(writer => {
      writer.WriteString("service", service);
      writer.WriteString("publicKey", publicKey);
      if (grants.Count > 0) {
        writer.WriteStartArray("grants");
        foreach (var grant in grants) {
          writer.WriteStringValue(grant);
        }
        writer.WriteEndArray();
      }
    });
    using var client = _client(args, createHandler);
    using var content = new StringContent(body, Encoding.UTF8, "application/json");
    using var response = await client.PostAsync(_path(args), content, cancellationToken);
    var text = await response.Content.ReadAsStringAsync(cancellationToken);
    if (!response.IsSuccessStatusCode) {
      throw new InvalidOperationException($"the central service refused the enrollment ({(int)response.StatusCode}): {_message(text)}");
    }
    using var credential = JsonDocument.Parse(text);
    var root = credential.RootElement;
    var grantsEnrolled = string.Join(", ", root.GetProperty("grants").EnumerateArray().Select(static g => g.GetString()));
    await output.WriteLineAsync($"Enrolled {root.GetProperty("service").GetString()} with grants {grantsEnrolled}.".AsMemory(), cancellationToken);
    await output.WriteLineAsync($"Credential id: {root.GetProperty("credentialId").GetGuid()}".AsMemory(), cancellationToken);
    await output.WriteLineAsync("Configure the service with Whizbang:Central:Client:Service, :CredentialId and :PrivateKey.".AsMemory(), cancellationToken);
    return EXIT_OK;
  }

  private static async Task<int> _revokeAsync(string[] args, TextWriter output, Func<HttpMessageHandler> createHandler, CancellationToken cancellationToken) {
    var credential = _option(args, "--credential") is { } value && Guid.TryParse(value, CultureInfo.InvariantCulture, out var id)
      ? id
      : throw new ArgumentException("revoke needs --credential <id>, the id enroll printed.");
    using var client = _client(args, createHandler);
    using var response = await client.DeleteAsync($"{_path(args)}/credentials/{credential}", cancellationToken);
    if (response.StatusCode == System.Net.HttpStatusCode.NotFound) {
      throw new InvalidOperationException($"no credential {credential} that is not already revoked.");
    }
    if (!response.IsSuccessStatusCode) {
      throw new InvalidOperationException($"the central service refused the revocation ({(int)response.StatusCode}): "
        + _message(await response.Content.ReadAsStringAsync(cancellationToken)));
    }
    await output.WriteLineAsync($"Revoked {credential}: no new token is issued for it; tokens already issued expire within their lifetime.".AsMemory(), cancellationToken);
    return EXIT_OK;
  }

  // A pass runs batch after batch, each from where the last stopped, until the end of the keys; while keys remain, another
  // pass starts at the beginning, and one that re-wraps nothing fails rather than loop.
  private static async Task<int> _migrateKeysAsync(string[] args, TextWriter output, Func<HttpMessageHandler> createHandler,
      CancellationToken cancellationToken) {
    var size = 1000;
    if (_option(args, "--batch-size") is { } asked && (!int.TryParse(asked, CultureInfo.InvariantCulture, out size) || size <= 0)) {
      throw new ArgumentException("--batch-size must be a positive number of keys.");
    }
    using var client = _client(args, createHandler);
    var path = (_option(args, "--path") ?? "/whizbang/central/key-migration").TrimEnd('/');
    if (args.Contains("--dry-run")) {
      using var status = await _reportAsync(await client.GetAsync(path, cancellationToken), cancellationToken);
      var root = status.RootElement;
      await output.WriteLineAsync(($"{root.GetProperty("remaining").GetInt64()} of {root.GetProperty("total").GetInt64()} keys are not yet wrapped under "
        + $"{root.GetProperty("backend").GetString()} ({root.GetProperty("keyEncryptionKeyId").GetString()}); still read: {_sources(root)}. Nothing was changed.").AsMemory(),
        cancellationToken);
      return EXIT_OK;
    }
    string? after = null;
    long pass = 0;
    while (true) {
      var body = _json(writer => {
        writer.WriteNumber("max", size);
        if (after is not null) {
          writer.WritePropertyName("after");
          writer.WriteRawValue(after);
        }
      });
      using var content = new StringContent(body, Encoding.UTF8, "application/json");
      using var report = await _reportAsync(await client.PostAsync(path, content, cancellationToken), cancellationToken);
      var root = report.RootElement;
      var remaining = root.GetProperty("remaining").GetInt64();
      pass += root.GetProperty("migrated").GetInt64();
      await output.WriteLineAsync($"Re-wrapped {root.GetProperty("migrated").GetInt64()} keys: {remaining} of {root.GetProperty("total").GetInt64()} left.".AsMemory(),
        cancellationToken);
      if (remaining == 0) {
        await output.WriteLineAsync(($"Every key is wrapped under {root.GetProperty("backend").GetString()}. Still read: {_sources(root)}; remove a source's "
          + "configuration once nothing needs it.").AsMemory(), cancellationToken);
        return EXIT_OK;
      }
      if (root.TryGetProperty("next", out var next)) {
        after = next.GetRawText();
        continue;
      }
      if (pass == 0) {
        throw new InvalidOperationException($"{remaining} keys remain that a whole pass did not re-wrap; run --dry-run and check the central service's log.");
      }
      after = null;
      pass = 0;
    }
  }

  // The migration endpoint's report, or why it refused.
  private static async Task<JsonDocument> _reportAsync(HttpResponseMessage response, CancellationToken cancellationToken) {
    using (response) {
      var text = await response.Content.ReadAsStringAsync(cancellationToken);
      return response.IsSuccessStatusCode
        ? JsonDocument.Parse(text)
        : throw new InvalidOperationException($"the central service refused the key migration ({(int)response.StatusCode}): {_message(text)}");
    }
  }

  private static string _sources(JsonElement report) =>
    report.GetProperty("sources").GetArrayLength() == 0 ? "none" : string.Join(", ", report.GetProperty("sources").EnumerateArray().Select(static s => s.GetString()));

  private static HttpClient _client(string[] args, Func<HttpMessageHandler> createHandler) {
    var url = _option(args, "--url") ?? throw new ArgumentException("name the central service with --url <address>.");
    var client = new HttpClient(createHandler()) { BaseAddress = new Uri(url, UriKind.Absolute) };
    if (_option(args, "--bearer") is { } bearer) {
      client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
    }
    return client;
  }

  private static string _path(string[] args) => (_option(args, "--path") ?? "/whizbang/central/enrollment").TrimEnd('/');

  // The central service's refusal message, or the body as it came when it is not one (a proxy's page, for example).
  private static string _message(string body) {
    try {
      using var document = JsonDocument.Parse(body);
      return document.RootElement.TryGetProperty("message", out var message) ? message.GetString() ?? body : body;
    } catch (JsonException) {
      return body;
    }
  }

  private static string _json(Action<Utf8JsonWriter> write) {
    using var stream = new MemoryStream();
    using (var writer = new Utf8JsonWriter(stream)) {
      writer.WriteStartObject();
      write(writer);
      writer.WriteEndObject();
    }
    return Encoding.UTF8.GetString(stream.ToArray());
  }

  private static string? _option(string[] args, string name) {
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
  }

  private static List<string> _options(string[] args, string name) {
    List<string> values = [];
    for (var i = 0; i < args.Length - 1; i++) {
      if (args[i] == name) {
        values.Add(args[i + 1]);
      }
    }
    return values;
  }

  // Created, never overwritten, and on Unix readable by its owner only: it is the service's private key.
  private static async Task _writePrivateKeyAsync(string path, string pem, CancellationToken cancellationToken) {
    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
    if (!OperatingSystem.IsWindows()) {
      options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    }
    await using var stream = new FileStream(path, options);
    await stream.WriteAsync(Encoding.ASCII.GetBytes(pem), cancellationToken);
  }
}
