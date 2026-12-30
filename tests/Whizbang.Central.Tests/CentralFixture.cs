// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Central.Client;
using Whizbang.Core.Offloads;

namespace Whizbang.Central.Tests;
using Whizbang.Core.Security;

/// <summary>An issuer over an in-memory directory and a fake clock, with a service enrolled and an external issuer trusted.</summary>
internal sealed class CentralFixture : IDisposable {
  internal const string EXTERNAL_ISSUER = "https://login.example/tenant/v2.0";
  internal const string EXTERNAL_AUDIENCE = "api://whizbang-central";

  internal CentralFixture(Action<WhizbangCentralOptions>? configure = null, HttpMessageHandler? issuerKeys = null) {
    Clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-09T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    Wrapper = new LocalAesKeyWrapper("central-test", RandomNumberGenerator.GetBytes(32));
    var rsa = ExternalKey.ExportParameters(false);
    Options.TrustedIssuers.Add(new CentralTrustedIssuer {
      Issuer = EXTERNAL_ISSUER,
      Audience = EXTERNAL_AUDIENCE,
      Jwks = $$"""{"keys":[{"kty":"RSA","kid":"ext-1","n":"{{Base64Url.EncodeToString(rsa.Modulus)}}","e":"{{Base64Url.EncodeToString(rsa.Exponent)}}"}]}""",
    });
    configure?.Invoke(Options);
    SigningKeys = new CentralSigningKeys(Registry, Wrapper, Options, Clock);
    Issuers = new CentralTrustedIssuers(Options, new Clients(issuerKeys ?? new NoNetwork()), Clock);
    Tokens = new CentralTokenService(Registry, SigningKeys, Issuers, Options, Clock);
  }

  internal FakeTimeProvider Clock { get; }
  internal LocalAesKeyWrapper Wrapper { get; }
  internal WhizbangCentralOptions Options { get; } = new();
  internal InMemoryCentralDirectory Registry { get; } = new();
  internal CentralSigningKeys SigningKeys { get; }
  internal CentralTrustedIssuers Issuers { get; }
  internal CentralTokenService Tokens { get; }
  internal ECDsa ServiceKey { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);
  internal RSA ExternalKey { get; } = RSA.Create(2048);

  internal string ServicePublicKey => ServiceKey.ExportSubjectPublicKeyInfoPem();

  internal async Task<CentralCredential> EnrollAsync(string service = "orders", IReadOnlyCollection<string>? grants = null) =>
    await Registry.EnrollAsync(service, ServicePublicKey, grants);

  /// <summary>An assertion as a service makes one, with any claim overridden or removed (null).</summary>
  internal string Assertion(Guid credentialId, string service = "orders", ECDsa? key = null, Dictionary<string, object?>? claims = null,
      string? keyId = null) {
    var now = Clock.GetUtcNow();
    var values = new Dictionary<string, object?> {
      ["iss"] = service,
      ["sub"] = service,
      ["aud"] = "whizbang-central",
      ["iat"] = now.ToUnixTimeSeconds(),
      ["exp"] = now.AddMinutes(2).ToUnixTimeSeconds(),
      ["jti"] = Guid.NewGuid().ToString("N"),
    };
    foreach (var (name, value) in claims ?? []) {
      values[name] = value;
    }
    return CompactJwt.SignEs256(key ?? ServiceKey, keyId ?? credentialId.ToString("D"), writer => _write(writer, values));
  }

  /// <summary>A token the trusted external issuer signed (RS256), with any claim overridden or removed (null).</summary>
  internal string External(string subject = "workload-1", Dictionary<string, object?>? claims = null, string? keyId = "ext-1",
      string algorithm = "RS256", RSA? key = null) {
    var now = Clock.GetUtcNow();
    var values = new Dictionary<string, object?> {
      ["iss"] = EXTERNAL_ISSUER,
      ["aud"] = EXTERNAL_AUDIENCE,
      ["sub"] = subject,
      ["exp"] = now.AddHours(1).ToUnixTimeSeconds(),
    };
    foreach (var (name, value) in claims ?? []) {
      values[name] = value;
    }
    var header = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(keyId is null
      ? $$"""{"alg":"{{algorithm}}"}"""
      : $$"""{"alg":"{{algorithm}}","kid":"{{keyId}}"}"""));
    var payload = Base64Url.EncodeToString(_json(values));
#pragma warning disable S5542 // RS256 is PKCS #1 v1.5 by definition (RFC 7518): the external issuer signs this way.
    var signature = (key ?? ExternalKey).SignData(Encoding.ASCII.GetBytes($"{header}.{payload}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
#pragma warning restore S5542
    return $"{header}.{payload}.{Base64Url.EncodeToString(signature)}";
  }

  public void Dispose() {
    SigningKeys.Dispose();
    Issuers.Dispose();
    ServiceKey.Dispose();
    ExternalKey.Dispose();
  }

  private static byte[] _json(Dictionary<string, object?> values) {
    using var stream = new MemoryStream();
    using (var writer = new Utf8JsonWriter(stream)) {
      writer.WriteStartObject();
      _write(writer, values);
      writer.WriteEndObject();
    }
    return stream.ToArray();
  }

  private static void _write(Utf8JsonWriter writer, Dictionary<string, object?> values) {
    foreach (var (name, value) in values) {
      switch (value) {
        case null:
          break;
        case long number:
          writer.WriteNumber(name, number);
          break;
        case string[] many:
          writer.WriteStartArray(name);
          foreach (var item in many) {
            writer.WriteStringValue(item);
          }
          writer.WriteEndArray();
          break;
        default:
          writer.WriteString(name, (string)value);
          break;
      }
    }
  }

  private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory {
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
  }

  private sealed class NoNetwork : HttpMessageHandler {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
      throw new HttpRequestException("no network in a unit test");
  }
}

/// <summary>A trusted issuer's key endpoint: answers each request with the next key set, counting them.</summary>
internal sealed class IssuerKeys(params string[] keySets) : HttpMessageHandler {
  internal int Fetched { get; private set; }

  protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
    var json = keySets[Math.Min(Fetched, keySets.Length - 1)];
    Fetched++;
    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
  }
}
