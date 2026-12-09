// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Whizbang.Central.Client;
using Whizbang.Core.DataProtection;
using Whizbang.Core.OperatingMode;
using Whizbang.Hosting.AspNet;

namespace Whizbang.Central;

/// <summary>
/// The central service's endpoints (#2852). <see cref="MapWhizbangCentral"/> maps what every service calls: the token
/// exchange, the public signing keys and the batched key operations under <c>/whizbang/central/keys</c>, each refusing a
/// caller without a valid access token carrying its grant. <see cref="MapWhizbangCentralEnrollment"/> maps the operator's
/// enrollment endpoints, which the application must put behind its own authorization.
/// </summary>
/// <docs>fundamentals/security/central-service#endpoints</docs>
/// <tests>tests/Whizbang.Central.Component.Tests/CentralEndpointsTests.cs</tests>
public static class CentralEndpoints {
  private const string OPERATION_GET_OR_CREATE = "get-or-create";
  private const string OPERATION_GET = "get";
  private const string OPERATION_DESCRIBE = "describe";
  private const string OPERATION_DESTROY = "destroy";
  private const string OPERATION_INDEX_KEYS = "index-keys";

  /// <summary>
  /// Maps the token exchange (<c>POST /whizbang/central/token</c>), the public signing keys (<c>GET /whizbang/central/jwks</c>)
  /// and the key operations (<c>POST /whizbang/central/keys/get-or-create</c>, <c>get</c>, <c>describe</c>, <c>destroy</c>
  /// and <c>index-keys</c>). Every key operation needs a valid access token and its grant; none is open by default. The
  /// routes are exempt from the database availability gate, since they serve the key database, not the host's own.
  /// </summary>
  /// <param name="endpoints">The route builder.</param>
  /// <returns>The routes' group, for conventions such as rate limiting.</returns>
  /// <exception cref="InvalidOperationException">The central service is not registered (<c>AddWhizbangCentral</c>).</exception>
  public static RouteGroupBuilder MapWhizbangCentral(this IEndpointRouteBuilder endpoints) {
    throw new NotImplementedException();
  }

  /// <summary>
  /// Maps the operator's enrollment endpoints under <paramref name="pattern"/> (default <c>/whizbang/central/enrollment</c>):
  /// <c>POST</c> enrolls a service's public key (service, publicKey and grants); <c>DELETE /credentials/{id}</c> revokes a
  /// credential; <c>POST /external-identities</c> maps a cloud identity to a service and <c>DELETE /external-identities</c>
  /// (with the issuer and subject in the query) removes the mapping; <c>GET /destroys</c> reads the destroy audit. They
  /// decide who may reach keys, so map them behind the authorization the application chooses
  /// (<c>.RequireAuthorization(...)</c> on the returned group), or not at all and enroll with the CLI.
  /// </summary>
  /// <param name="endpoints">The route builder.</param>
  /// <param name="pattern">The routes' prefix.</param>
  /// <returns>The routes' group, for authorization.</returns>
  /// <exception cref="InvalidOperationException">The central service is not registered (<c>AddWhizbangCentral</c>).</exception>
  public static RouteGroupBuilder MapWhizbangCentralEnrollment(this IEndpointRouteBuilder endpoints, string pattern = CentralRoutes.ENROLLMENT) {
    throw new NotImplementedException();
  }

  private static async Task _tokenAsync(HttpContext http) {
    throw new NotImplementedException();
  }

  private static async Task _jwksAsync(HttpContext http) {
    throw new NotImplementedException();
  }

  private static async ValueTask<(KeysResponse, int)> _getOrCreateAsync(CentralServer server, CentralCaller caller, KeyRefsRequest request, CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  private static async ValueTask<(KeysResponse, int)> _getAsync(CentralServer server, CentralCaller caller, GetRequest request, CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  private static async ValueTask<(RefsResponse, int)> _describeAsync(CentralServer server, CentralCaller caller, SelectorRequest request, CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  private static async ValueTask<(RefsResponse, int)> _destroyAsync(CentralServer server, CentralCaller caller, SelectorRequest request, CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  private static async ValueTask<(IndexKeysResponse, int)> _indexKeysAsync(CentralServer server, CentralCaller caller, IndexKeysRequest request, CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  private static SubjectKeySelector _closed(SelectorWire wire) {
    throw new NotImplementedException();
  }

  private static KeysResponse _keysResponse(IReadOnlyDictionary<SubjectKeyRef, SubjectKey> keys) =>
    new([.. keys.Select(static k => new KeyWire(KeyRefWire.From(k.Key), k.Value.DekId, k.Value.Version, k.Value.Material.ToArray()))]);

  // Every key route goes through here: a valid access token, every grant the operation needs, then the operation.
  private static RequestDelegate _keys<TRequest, TResponse>(
      string operation, string[] grants, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo,
      Func<CentralServer, CentralCaller, TRequest, CancellationToken, ValueTask<(TResponse Response, int Keys)>> handle,
      Func<TRequest, bool>? writes = null) where TRequest : class =>
    async http => {
      var server = _server(http);
      await server.Directory.EnsureReadyAsync(http.RequestAborted).ConfigureAwait(false);
      var bearer = http.Request.Headers.Authorization.ToString();
      var caller = bearer.StartsWith("Bearer ", StringComparison.Ordinal)
        ? await server.Tokens.ValidateAsync(bearer["Bearer ".Length..].Trim(), http.RequestAborted).ConfigureAwait(false)
        : null;
      if (caller is null) {
        server.Metrics.Request("anonymous", operation, "unauthenticated");
        http.Response.Headers.WWWAuthenticate = "Bearer";
        await _errorAsync(http, StatusCodes.Status401Unauthorized, "unauthenticated", "A valid central-service access token is required.").ConfigureAwait(false);
        return;
      }
      if (grants.FirstOrDefault(g => !caller.Holds(g)) is { } missing) {
        server.Metrics.Request(caller.Service, operation, "forbidden");
        CentralLog.Forbidden(server.Logger, operation, caller.Service, missing);
        await _errorAsync(http, StatusCodes.Status403Forbidden, "forbidden", $"{caller.Service} lacks the {missing} grant {operation} needs.").ConfigureAwait(false);
        return;
      }
      var request = await _readAsync(http, requestInfo).ConfigureAwait(false);
      if (request is null) {
        server.Metrics.Request(caller.Service, operation, "bad_request");
        return;
      }
      // A destroy is a write: it follows the operating mode's rule for writes, as any other mutation does.
      if (writes?.Invoke(request) == true && server.OperatingState is { } state && !state.Can(OperatingCapabilities.COMMANDS_ACCEPT)) {
        server.Metrics.Request(caller.Service, operation, "operating_mode");
        http.Response.Headers[OperatingModeHttpHandler.HEADER] = state.Mode;
        await _errorAsync(http, StatusCodes.Status503ServiceUnavailable, "operating_mode",
          $"The central service is in {state.Mode}, which accepts no writes: destroys wait for a mode that does.").ConfigureAwait(false);
        return;
      }
      try {
        var (response, keys) = await handle(server, caller, request, http.RequestAborted).ConfigureAwait(false);
        server.Metrics.Request(caller.Service, operation, "ok", keys);
        await _writeAsync(http, StatusCodes.Status200OK, response, responseInfo).ConfigureAwait(false);
      } catch (ArgumentException ex) {
        server.Metrics.Request(caller.Service, operation, "bad_request");
        await _errorAsync(http, StatusCodes.Status400BadRequest, "bad_request", ex.Message).ConfigureAwait(false);
      }
    };

  private static async Task _enrollAsync(HttpContext http) {
    throw new NotImplementedException();
  }

  private static async Task _revokeAsync(HttpContext http) {
    throw new NotImplementedException();
  }

  private static async Task _mapIdentityAsync(HttpContext http) {
    throw new NotImplementedException();
  }

  private static async Task _unmapIdentityAsync(HttpContext http) {
    throw new NotImplementedException();
  }

  private static async Task _destroysAsync(HttpContext http) {
    throw new NotImplementedException();
  }

  private static CentralServer _server(HttpContext http) => http.RequestServices.GetRequiredService<CentralServer>();

  // The body as T; a body that is not T is answered 400 here and null returned.
  private static async ValueTask<T?> _readAsync<T>(HttpContext http, JsonTypeInfo<T> info) where T : class {
    try {
      if (await JsonSerializer.DeserializeAsync(http.Request.Body, info, http.RequestAborted).ConfigureAwait(false) is { } value) {
        return value;
      }
    } catch (JsonException) {
      // Answered below, like an empty body.
    }
    await _errorAsync(http, StatusCodes.Status400BadRequest, "bad_request", "The body is not this endpoint's JSON request.").ConfigureAwait(false);
    return null;
  }

  private static async Task _writeAsync<T>(HttpContext http, int status, T value, JsonTypeInfo<T> info) {
    throw new NotImplementedException();
  }

  private static Task _errorAsync(HttpContext http, int status, string error, string message) =>
    _writeAsync(http, status, new ErrorResponse(error, message), CentralJsonContext.Default.ErrorResponse);
}
