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

    Options:
      --out <file>           keygen: where the private key goes (created, never overwritten; readable by its owner only)
      --url <address>        enroll, revoke: the central service's address
      --service <name>       enroll: the service's name
      --public-key <file>    enroll: the public key keygen printed
      --grant <grant>        enroll: a grant (keys:read, keys:create, keys:destroy, keys:describe); repeat for more.
                             None named: read and create
      --credential <id>      revoke: the credential id enroll printed
      --bearer <token>       enroll, revoke: a bearer token for the enrollment endpoint's authorization
      --path <route>         enroll, revoke: the enrollment endpoint's route (default /whizbang/central/enrollment)

    Examples:
      whizbang central keygen --out orders.central.pem > orders.central.pub.pem
      whizbang central enroll --url https://central.internal --service orders --public-key orders.central.pub.pem
      whizbang central enroll --url https://central.internal --service eraser --public-key eraser.pub.pem --grant keys:destroy
      whizbang central revoke --url https://central.internal --credential 0193b0a0-0000-7000-8000-000000000001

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
    throw new NotImplementedException();
  }

  private static async Task<int> _keygenAsync(string[] args, TextWriter output, Func<string, string, CancellationToken, Task> writePrivateKey,
      CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  private static async Task<int> _enrollAsync(string[] args, TextWriter output, Func<HttpMessageHandler> createHandler,
      Func<string, CancellationToken, Task<string>> readFile, CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  private static async Task<int> _revokeAsync(string[] args, TextWriter output, Func<HttpMessageHandler> createHandler, CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  private static HttpClient _client(string[] args, Func<HttpMessageHandler> createHandler) {
    throw new NotImplementedException();
  }

  private static string _path(string[] args) => (_option(args, "--path") ?? "/whizbang/central/enrollment").TrimEnd('/');

  // The central service's refusal message, or the body as it came when it is not one (a proxy's page, for example).
  private static string _message(string body) {
    throw new NotImplementedException();
  }

  private static string _json(Action<Utf8JsonWriter> write) {
    throw new NotImplementedException();
  }

  private static string? _option(string[] args, string name) {
    throw new NotImplementedException();
  }

  private static List<string> _options(string[] args, string name) {
    throw new NotImplementedException();
  }

  // Created, never overwritten, and on Unix readable by its owner only: it is the service's private key.
  private static async Task _writePrivateKeyAsync(string path, string pem, CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }
}
