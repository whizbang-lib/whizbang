// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.CLI.Central;

namespace Whizbang.CLI.Tests.Central;

/// <summary>
/// #2852: <c>whizbang central</c>. <c>keygen</c> writes the private key and prints only the public key; <c>enroll</c> posts the
/// public key with its grants to the enrollment endpoint and prints the credential id; <c>revoke</c> revokes one; a refusal
/// or a missing option fails with why.
/// </summary>
/// <code-under-test>tools/Whizbang.CLI/Central/CentralCommand.cs</code-under-test>
public class CentralCommandTests {
  private sealed class Recorder(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler {
    internal List<(HttpMethod Method, string Uri, string? Authorization, string Body)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
      var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
      Requests.Add((request.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(), body));
      return answer(request, body);
    }
  }

  private static HttpResponseMessage _json(HttpStatusCode status, string json) =>
    new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

  private static async Task<(int Exit, string Output, string Error)> _runAsync(string[] args, Recorder? handler = null,
      Dictionary<string, string>? files = null, Dictionary<string, string>? written = null) {
    await using var output = new StringWriter();
    await using var error = new StringWriter();
    var exit = await CentralCommand.RunAsync(args, output, error, () => handler ?? new Recorder(static (_, _) => throw new HttpRequestException("no network")),
      (path, pem, _) => {
        written![path] = pem;
        return Task.CompletedTask;
      },
      (path, _) => files is not null && files.TryGetValue(path, out var text) ? Task.FromResult(text) : throw new IOException($"no file {path}"),
      CancellationToken.None);
    return (exit, output.ToString(), error.ToString());
  }

  [Test]
  public async Task Keygen_WritesThePrivateKey_AndPrintsOnlyThePublicKey_OfOneP256PairAsync() {
    var written = new Dictionary<string, string>();

    var (exit, output, _) = await _runAsync(["keygen", "--out", "orders.pem"], written: written);

    await Assert.That(exit).IsEqualTo(CentralCommand.EXIT_OK);
    await Assert.That(output).StartsWith("-----BEGIN PUBLIC KEY-----");
    await Assert.That(output).DoesNotContain("PRIVATE");
    using var key = ECDsa.Create();
    key.ImportFromPem(written["orders.pem"]);
    await Assert.That(key.KeySize).IsEqualTo(256);
    await Assert.That(key.ExportSubjectPublicKeyInfoPem().Trim()).IsEqualTo(output.Trim());
    await Assert.That(CentralCommand.SuppressesBanner(["central", "keygen", "--out", "x"])).IsTrue();
    await Assert.That(CentralCommand.SuppressesBanner(["central", "enroll"])).IsFalse();
    await Assert.That(CentralCommand.SuppressesBanner(["audit"])).IsFalse();
  }

  [Test]
  public async Task Enroll_PostsThePublicKeyAndGrants_WithTheBearer_AndPrintsTheCredentialIdAsync() {
    var credential = Guid.Parse("0193b0a0-0000-7000-8000-0000000000e1");
    var handler = new Recorder((_, _) => _json(HttpStatusCode.Created,
      $$"""{"service":"eraser","credentialId":"{{credential}}","grants":["keys:destroy"]}"""));

    var (exit, output, _) = await _runAsync(
      ["enroll", "--url", "https://central.test", "--service", "eraser", "--public-key", "eraser.pub", "--grant", "keys:destroy", "--bearer", "op-token"],
      handler, files: new() { ["eraser.pub"] = "-----BEGIN PUBLIC KEY-----\nAAA\n-----END PUBLIC KEY-----" });
    var sent = handler.Requests.Single();
    using var body = JsonDocument.Parse(sent.Body);

    await Assert.That(exit).IsEqualTo(CentralCommand.EXIT_OK);
    await Assert.That(sent.Method).IsEqualTo(HttpMethod.Post);
    await Assert.That(sent.Uri).IsEqualTo("https://central.test/whizbang/central/enrollment");
    await Assert.That(sent.Authorization).IsEqualTo("Bearer op-token");
    await Assert.That(body.RootElement.GetProperty("service").GetString()).IsEqualTo("eraser");
    await Assert.That(body.RootElement.GetProperty("publicKey").GetString()).Contains("BEGIN PUBLIC KEY");
    await Assert.That(body.RootElement.GetProperty("grants")[0].GetString()).IsEqualTo("keys:destroy");
    await Assert.That(output).Contains(credential.ToString());
    await Assert.That(output).Contains("keys:destroy");
  }

  [Test]
  public async Task Enroll_WithNoGrants_LeavesThemToTheDefault_OnARoutedPathAsync() {
    var handler = new Recorder(static (_, _) => _json(HttpStatusCode.Created,
      """{"service":"orders","credentialId":"0193b0a0-0000-7000-8000-0000000000e2","grants":["keys:read","keys:create"]}"""));

    var (exit, _, _) = await _runAsync(["enroll", "--url", "https://central.test", "--service", "orders", "--public-key", "k", "--path", "/ops/central/"],
      handler, files: new() { ["k"] = "pem" });
    using var body = JsonDocument.Parse(handler.Requests.Single().Body);

    await Assert.That(exit).IsEqualTo(CentralCommand.EXIT_OK);
    await Assert.That(handler.Requests.Single().Uri).IsEqualTo("https://central.test/ops/central");
    await Assert.That(handler.Requests.Single().Authorization).IsNull();
    await Assert.That(body.RootElement.TryGetProperty("grants", out _)).IsFalse();
  }

  [Test]
  public async Task Revoke_DeletesTheCredential_AndSaysWhatRevokingMeansAsync() {
    var credential = Guid.Parse("0193b0a0-0000-7000-8000-0000000000e3");
    var handler = new Recorder(static (_, _) => new HttpResponseMessage(HttpStatusCode.NoContent));

    var (exit, output, _) = await _runAsync(["revoke", "--url", "https://central.test", "--credential", credential.ToString()], handler);

    await Assert.That(exit).IsEqualTo(CentralCommand.EXIT_OK);
    await Assert.That(handler.Requests.Single().Method).IsEqualTo(HttpMethod.Delete);
    await Assert.That(handler.Requests.Single().Uri).IsEqualTo($"https://central.test/whizbang/central/enrollment/credentials/{credential}");
    await Assert.That(output).Contains("no new token");
  }

  [Test]
  public async Task ARefusalOrAMissingOption_FailsWithWhyAsync() {
    var refused = new Recorder(static (_, _) => _json(HttpStatusCode.BadRequest, """{"error":"bad_request","message":"not a P-256 key"}"""));
    var proxy = new Recorder(static (_, _) => _json(HttpStatusCode.Forbidden, "<html>denied</html>"));
    var gone = new Recorder(static (_, _) => new HttpResponseMessage(HttpStatusCode.NotFound));
    var nullMessage = new Recorder(static (_, _) => _json(HttpStatusCode.Conflict, """{"message":null}"""));
    var broken = new Recorder(static (_, _) => _json(HttpStatusCode.InternalServerError, """{"error":"x"}"""));
    var key = new Dictionary<string, string> { ["k"] = "pem" };
    var id = Guid.CreateVersion7().ToString();
    var cases = new (string[] Args, Recorder? Handler, string Why)[] {
      (["keygen"], null, "--out"),
      (["enroll", "--url", "https://c", "--public-key", "k"], null, "--service"),
      (["enroll", "--url", "https://c", "--service", "s"], null, "--public-key"),
      (["enroll", "--service", "s", "--public-key", "k"], null, "--url"),
      (["enroll", "--url", "https://c", "--service", "s", "--public-key", "missing"], null, "no file missing"),
      (["enroll", "--url", "https://c", "--service", "s", "--public-key", "k"], null, "no network"),
      (["enroll", "--url", "https://c", "--service", "s", "--public-key", "k"], refused, "not a P-256 key"),
      (["enroll", "--url", "https://c", "--service", "s", "--public-key", "k"], proxy, "<html>denied</html>"),
      (["enroll", "--url", "https://c", "--service", "s", "--public-key", "k"], nullMessage, "{\"message\":null}"),
      (["revoke", "--url", "https://c"], null, "--credential"),
      (["revoke", "--url", "https://c", "--credential", "not-a-guid"], null, "--credential"),
      (["revoke", "--url", "https://c", "--credential", id], gone, "already revoked"),
      (["revoke", "--url", "https://c", "--credential", id], broken, "500"),
      (["rotate"], null, "Unknown central subcommand"),
    };

    foreach (var (args, handler, why) in cases) {
      var (exit, _, error) = await _runAsync(args, handler, files: key);
      await Assert.That(exit).IsEqualTo(CentralCommand.EXIT_FAILED);
      await Assert.That(error).Contains(why);
      await Assert.That(error).Contains("whizbang central --help");
    }
  }

  [Test]
  public async Task Help_IsPrinted_AndNoSubcommandIsAFailureAsync() {
    var (help, helpOutput, _) = await _runAsync(["--help"]);
    var (none, noneOutput, _) = await _runAsync([]);

    await Assert.That(help).IsEqualTo(CentralCommand.EXIT_OK);
    await Assert.That(none).IsEqualTo(CentralCommand.EXIT_FAILED);
    await Assert.That(helpOutput).Contains("whizbang central keygen");
    await Assert.That(noneOutput).Contains("Subcommands:");
  }

  // #3065: whizbang central migrate-keys.
  private static string _report(long migrated, long remaining, long total, string? next, bool dryRun = false, string sources = """["key-database"]""") =>
    $$"""{"backend":"azure-key-vault","sources":{{sources}},"keyEncryptionKeyId":"vault:azure-key-vault:k","total":{{total}},"remaining":{{remaining}},"migrated":{{migrated}},{{(next is null ? "" : $"\"next\":{next},")}}"dryRun":{{(dryRun ? "true" : "false")}}}""";

  [Test]
  public async Task MigrateKeys_PostsBatchesUntilNothingIsLeft_EachStartingAtThePreviousNext_AndPrintsProgressAsync() {
    const string NEXT = """{"subject":"0193b0a0-0000-7000-8000-000000000001","class":"PersonalData","purpose":""}""";
    var answers = new Queue<string>([_report(10, 5, 15, NEXT), _report(5, 0, 15, null)]);
    var handler = new Recorder((_, _) => _json(HttpStatusCode.OK, answers.Dequeue()));

    var (exit, output, _) = await _runAsync(["migrate-keys", "--url", "https://central.test", "--batch-size", "500", "--bearer", "op-token"], handler);
    using var first = JsonDocument.Parse(handler.Requests[0].Body);
    using var second = JsonDocument.Parse(handler.Requests[1].Body);

    await Assert.That(exit).IsEqualTo(CentralCommand.EXIT_OK);
    await Assert.That(handler.Requests.Count).IsEqualTo(2);
    await Assert.That(handler.Requests.All(static r => r.Method == HttpMethod.Post && r.Uri == "https://central.test/whizbang/central/key-migration")).IsTrue();
    await Assert.That(handler.Requests[0].Authorization).IsEqualTo("Bearer op-token");
    await Assert.That(first.RootElement.GetProperty("max").GetInt32()).IsEqualTo(500);
    await Assert.That(first.RootElement.TryGetProperty("after", out _)).IsFalse();
    await Assert.That(second.RootElement.GetProperty("after").GetProperty("subject").GetString()).IsEqualTo("0193b0a0-0000-7000-8000-000000000001");
    await Assert.That(output).Contains("Re-wrapped 10 keys: 5 of 15 left.");
    await Assert.That(output).Contains("Re-wrapped 5 keys: 0 of 15 left.");
    await Assert.That(output).Contains("Every key is wrapped under azure-key-vault");
    await Assert.That(output).Contains("key-database");
  }

  [Test]
  public async Task MigrateKeys_DryRun_ReadsTheStatus_AndChangesNothingAsync() {
    var handler = new Recorder((_, _) => _json(HttpStatusCode.OK, _report(0, 7, 9, null, dryRun: true, sources: "[]")));

    var (exit, output, _) = await _runAsync(["migrate-keys", "--url", "https://central.test", "--dry-run", "--path", "/ops/keys/"], handler);
    var sent = handler.Requests.Single();

    await Assert.That(exit).IsEqualTo(CentralCommand.EXIT_OK);
    await Assert.That(sent.Method).IsEqualTo(HttpMethod.Get);
    await Assert.That(sent.Uri).IsEqualTo("https://central.test/ops/keys");
    await Assert.That(output).Contains("7 of 9 keys are not yet wrapped under azure-key-vault");
    await Assert.That(output).Contains("still read: none");
    await Assert.That(output).Contains("Nothing was changed.");
  }

  [Test]
  public async Task MigrateKeys_StartsAnotherPassWhileKeysRemain_AndFailsWhenAPassReWrapsNothingAsync() {
    var answers = new Queue<string>([_report(3, 2, 5, null), _report(0, 2, 5, null)]);
    var handler = new Recorder((_, _) => _json(HttpStatusCode.OK, answers.Dequeue()));
    var refused = new Recorder(static (_, _) => _json(HttpStatusCode.Conflict, """{"error":"unreadable_key","message":"no backend unwraps retired-kek"}"""));

    var (exit, _, error) = await _runAsync(["migrate-keys", "--url", "https://central.test"], handler);
    var (refusedExit, _, refusedError) = await _runAsync(["migrate-keys", "--url", "https://central.test"], refused);
    var (badSize, _, badSizeError) = await _runAsync(["migrate-keys", "--url", "https://central.test", "--batch-size", "none"]);
    using var second = JsonDocument.Parse(handler.Requests[1].Body);

    await Assert.That(exit).IsEqualTo(CentralCommand.EXIT_FAILED);
    await Assert.That(second.RootElement.TryGetProperty("after", out _)).IsFalse().Because("a pass that reached the end starts again at the beginning");
    await Assert.That(second.RootElement.GetProperty("max").GetInt32()).IsEqualTo(1000);
    await Assert.That(error).Contains("2 keys remain");
    await Assert.That(refusedExit).IsEqualTo(CentralCommand.EXIT_FAILED);
    await Assert.That(refusedError).Contains("retired-kek");
    await Assert.That(badSize).IsEqualTo(CentralCommand.EXIT_FAILED);
    await Assert.That(badSizeError).Contains("--batch-size");
  }
}
