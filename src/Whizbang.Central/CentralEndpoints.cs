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
  private const string OPERATION_ERASURE_SEQUENCE = "erasure-sequence";
  private const string OPERATION_ERASURES = "erasures";
  private const string OPERATION_VERSIONS = "versions";
  private const string OPERATION_ROTATE = "rotate";
  private const string OPERATION_RETIRE_VERSIONS = "retire-versions";

  /// <summary>The most erasures one feed read returns, whatever is asked.</summary>
  internal const int MAX_ERASURES_PER_READ = 1000;

  // The error codes a refusal carries, and the outcomes the metrics count; each names the same thing in both places.
  private const string BAD_REQUEST = "bad_request";
  private const string UNAUTHENTICATED = "unauthenticated";
  private const string FORBIDDEN = "forbidden";
  private const string OPERATING_MODE = "operating_mode";
  private const string TOKEN_REFUSED = "token_refused";
  private const string ISSUER_UNAVAILABLE = "issuer_unavailable";
  private const string REFUSED = "refused";
  private const string UNREADABLE_KEY = "unreadable_key";
  private const string ISSUED = "issued";
  private const string OK = "ok";

  /// <summary>
  /// Maps the token exchange (<c>POST /whizbang/central/token</c>), the public signing keys (<c>GET /whizbang/central/jwks</c>)
  /// and the key operations (<c>POST /whizbang/central/keys/get-or-create</c>, <c>get</c>, <c>describe</c>, <c>destroy</c>
  /// and <c>index-keys</c>), and the erasure feed (<c>GET /whizbang/central/keys/erasures/sequence</c>, and
  /// <c>GET /whizbang/central/keys/erasures?after=&amp;max=</c>), whose head every key response also carries. Every key
  /// operation needs a valid access token and its grant; none is open by default. The
  /// routes are exempt from the database availability gate, since they serve the key database, not the host's own.
  /// </summary>
  /// <param name="endpoints">The route builder.</param>
  /// <returns>The routes' group, for conventions such as rate limiting.</returns>
  /// <exception cref="InvalidOperationException">The central service is not registered (<c>AddWhizbangCentral</c>).</exception>
  public static RouteGroupBuilder MapWhizbangCentral(this IEndpointRouteBuilder endpoints) {
    ArgumentNullException.ThrowIfNull(endpoints);
    _ = endpoints.ServiceProvider.GetService<CentralServer>()
      ?? throw new InvalidOperationException("MapWhizbangCentral needs the central service: call AddWhizbangCentral() first.");
    endpoints.ServiceProvider.GetService<WhizbangAvailabilityExemptions>()?.Add(CentralRoutes.ROOT);
    var group = endpoints.MapGroup(string.Empty);
    group.MapPost(CentralRoutes.TOKEN, _tokenAsync);
    group.MapGet(CentralRoutes.JWKS, _jwksAsync);
    group.MapPost(CentralRoutes.GET_OR_CREATE, _keys(OPERATION_GET_OR_CREATE, [CentralGrants.KEYS_READ, CentralGrants.KEYS_CREATE],
      static http => _readAsync(http, CentralJsonContext.Default.KeyRefsRequest), CentralJsonContext.Default.KeysResponse,
      _getOrCreateAsync, static (r, head) => r with { ErasureSequence = head }));
    group.MapPost(CentralRoutes.GET, _keys(OPERATION_GET, [CentralGrants.KEYS_READ],
      static http => _readAsync(http, CentralJsonContext.Default.GetRequest), CentralJsonContext.Default.KeysResponse,
      _getAsync, static (r, head) => r with { ErasureSequence = head }));
    group.MapPost(CentralRoutes.DESCRIBE, _keys(OPERATION_DESCRIBE, [CentralGrants.KEYS_DESCRIBE],
      static http => _readAsync(http, CentralJsonContext.Default.SelectorRequest), CentralJsonContext.Default.RefsResponse,
      _describeAsync, static (r, head) => r with { ErasureSequence = head }));
    group.MapPost(CentralRoutes.DESTROY, _keys(OPERATION_DESTROY, [CentralGrants.KEYS_DESTROY],
      static http => _readAsync(http, CentralJsonContext.Default.SelectorRequest), CentralJsonContext.Default.RefsResponse,
      _destroyAsync, static (r, head) => r with { ErasureSequence = head }, static r => !r.DryRun));
    // #3009: the same three operations for a selector that carries an age bound, on routes of their own (see
    // CentralRoutes): the key database applies the bound, and a central service without these routes refuses the call.
    group.MapPost(CentralRoutes.GET_AGED, _keys(OPERATION_GET, [CentralGrants.KEYS_READ],
      static http => _readAsync(http, CentralJsonContext.Default.GetRequest), CentralJsonContext.Default.KeysResponse,
      _getAsync, static (r, head) => r with { ErasureSequence = head }));
    group.MapPost(CentralRoutes.DESCRIBE_AGED, _keys(OPERATION_DESCRIBE, [CentralGrants.KEYS_DESCRIBE],
      static http => _readAsync(http, CentralJsonContext.Default.SelectorRequest), CentralJsonContext.Default.RefsResponse,
      _describeAsync, static (r, head) => r with { ErasureSequence = head }));
    group.MapPost(CentralRoutes.DESTROY_AGED, _keys(OPERATION_DESTROY, [CentralGrants.KEYS_DESTROY],
      static http => _readAsync(http, CentralJsonContext.Default.SelectorRequest), CentralJsonContext.Default.RefsResponse,
      _destroyAsync, static (r, head) => r with { ErasureSequence = head }, static r => !r.DryRun));
    group.MapPost(CentralRoutes.INDEX_KEYS, _keys(OPERATION_INDEX_KEYS, [CentralGrants.KEYS_READ],
      static http => _readAsync(http, CentralJsonContext.Default.IndexKeysRequest), CentralJsonContext.Default.IndexKeysResponse,
      _indexKeysAsync, static (r, head) => r with { ErasureSequence = head }));
    // The erasure feed (#2852) needs keys:read, the grant every service that reads protected data holds: a service must
    // follow the feed to drop and cascade what was erased, and the feed carries references, never key material.
    group.MapGet(CentralRoutes.ERASURE_SEQUENCE, _keys(OPERATION_ERASURE_SEQUENCE, [CentralGrants.KEYS_READ],
      static _ => ValueTask.FromResult<FeedQuery?>(FeedQuery.None), CentralJsonContext.Default.ErasureSequenceResponse,
      static (_, _, _, _) => ValueTask.FromResult((new ErasureSequenceResponse(0), 0)), static (r, head) => r with { ErasureSequence = head }));
    group.MapGet(CentralRoutes.ERASURES, _keys(OPERATION_ERASURES, [CentralGrants.KEYS_READ],
      _readFeedQueryAsync, CentralJsonContext.Default.ErasuresResponse, _erasuresAsync, static (r, head) => r with { ErasureSequence = head }));
    // #3089: key versions. Reading every version is a read; rotating and retiring answer a suspected compromise and are
    // writes, so they need keys:destroy and follow the operating mode's rule for writes.
    group.MapPost(CentralRoutes.VERSIONS, _keys(OPERATION_VERSIONS, [CentralGrants.KEYS_READ],
      static http => _readAsync(http, CentralJsonContext.Default.KeyRefsRequest), CentralJsonContext.Default.KeyVersionsResponse,
      _versionsAsync, static (r, head) => r with { ErasureSequence = head }));
    group.MapPost(CentralRoutes.ROTATE, _keys(OPERATION_ROTATE, [CentralGrants.KEYS_DESTROY],
      static http => _readAsync(http, CentralJsonContext.Default.KeyRefsRequest), CentralJsonContext.Default.KeysResponse,
      _rotateAsync, static (r, head) => r with { ErasureSequence = head }, static _ => true));
    group.MapPost(CentralRoutes.RETIRE_VERSIONS, _keys(OPERATION_RETIRE_VERSIONS, [CentralGrants.KEYS_DESTROY],
      static http => _readAsync(http, CentralJsonContext.Default.RetireVersionsRequest), CentralJsonContext.Default.VersionsResponse,
      _retireVersionsAsync, static (r, head) => r with { ErasureSequence = head }, static r => !r.DryRun));
    return group;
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
    ArgumentNullException.ThrowIfNull(endpoints);
    ArgumentException.ThrowIfNullOrEmpty(pattern);
    _ = endpoints.ServiceProvider.GetService<CentralServer>()
      ?? throw new InvalidOperationException("MapWhizbangCentralEnrollment needs the central service: call AddWhizbangCentral() first.");
    endpoints.ServiceProvider.GetService<WhizbangAvailabilityExemptions>()?.Add(pattern);
    var group = endpoints.MapGroup(pattern);
    group.MapPost(string.Empty, _enrollAsync);
#pragma warning disable ASP0018 // The RequestDelegate reads it from RouteValues: no parameter binding, so nothing needs runtime code generation (AOT).
    group.MapDelete("/credentials/{credentialId:guid}", _revokeAsync);
#pragma warning restore ASP0018
    group.MapPost("/external-identities", _mapIdentityAsync);
    group.MapDelete("/external-identities", _unmapIdentityAsync);
    group.MapGet("/destroys", _destroysAsync);
    return group;
  }

  /// <summary>
  /// Maps the operator's backend migration under <paramref name="pattern"/> (default <c>/whizbang/central/key-migration</c>,
  /// #3065): <c>GET</c> is the dry run (the backend keys are wrapped under, the backends still read, and how many keys are
  /// not yet under it), and <c>POST</c> re-wraps one bounded batch (body <c>{"max":1000,"after":{...}}</c>, the
  /// <c>next</c> of the previous answer) and answers the same report. <c>whizbang central migrate-keys</c> calls them until
  /// nothing is left. They rewrite every key's wrap, so map them behind the authorization the application chooses
  /// (<c>.RequireAuthorization(...)</c> on the returned group), as the enrollment endpoints are.
  /// </summary>
  /// <param name="endpoints">The route builder.</param>
  /// <param name="pattern">The routes' prefix.</param>
  /// <returns>The routes' group, for authorization.</returns>
  /// <exception cref="InvalidOperationException">The central service is not registered (<c>AddWhizbangCentral</c>).</exception>
  public static RouteGroupBuilder MapWhizbangCentralKeyMigration(this IEndpointRouteBuilder endpoints, string pattern = CentralRoutes.KEY_MIGRATION) {
    ArgumentNullException.ThrowIfNull(endpoints);
    ArgumentException.ThrowIfNullOrEmpty(pattern);
    _ = endpoints.ServiceProvider.GetService<CentralServer>()
      ?? throw new InvalidOperationException("MapWhizbangCentralKeyMigration needs the central service: call AddWhizbangCentral() first.");
    endpoints.ServiceProvider.GetService<WhizbangAvailabilityExemptions>()?.Add(pattern);
    var group = endpoints.MapGroup(pattern);
    group.MapGet(string.Empty, _migrationStatusAsync);
    group.MapPost(string.Empty, _migrateAsync);
    return group;
  }

  private static async Task _tokenAsync(HttpContext http) {
    var server = _server(http);
    await server.Directory.EnsureReadyAsync(http.RequestAborted).ConfigureAwait(false);
    var request = await _readAsync(http, CentralJsonContext.Default.TokenRequest).ConfigureAwait(false);
    if (request is null) {
      return;
    }
    try {
      var (token, refusal) = await server.Tokens.ExchangeAsync(request, http.RequestAborted).ConfigureAwait(false);
      if (token is null) {
        server.Metrics.Token(REFUSED);
        CentralLog.TokenRefused(server.Logger, refusal!);
        await _errorAsync(http, StatusCodes.Status401Unauthorized, TOKEN_REFUSED, refusal!).ConfigureAwait(false);
        return;
      }
      server.Metrics.Token(ISSUED);
      await _writeAsync(http, StatusCodes.Status200OK, token, CentralJsonContext.Default.TokenResponse).ConfigureAwait(false);
    } catch (HttpRequestException ex) {
      server.Metrics.Token(ISSUER_UNAVAILABLE);
      CentralLog.IssuerUnavailable(server.Logger, ex);
      await _errorAsync(http, StatusCodes.Status503ServiceUnavailable, ISSUER_UNAVAILABLE,
        "The trusted issuer's signing keys could not be fetched.").ConfigureAwait(false);
    }
  }

  private static async Task _jwksAsync(HttpContext http) {
    var server = _server(http);
    await server.Directory.EnsureReadyAsync(http.RequestAborted).ConfigureAwait(false);
    var keys = await server.SigningKeys.PublishedAsync(http.RequestAborted).ConfigureAwait(false);
    await _writeAsync(http, StatusCodes.Status200OK, keys, CentralJsonContext.Default.JwksResponse).ConfigureAwait(false);
  }

  private static async ValueTask<(KeysResponse, int)> _getOrCreateAsync(CentralServer server, CentralCaller caller, KeyRefsRequest request, CancellationToken cancellationToken) {
    var keys = await server.Backend.GetOrCreateManyAsync([.. request.Refs.Select(static r => r.ToRef())], cancellationToken).ConfigureAwait(false);
    return (_keysResponse(keys), keys.Count);
  }

  private static async ValueTask<(KeysResponse, int)> _getAsync(CentralServer server, CentralCaller caller, GetRequest request, CancellationToken cancellationToken) {
    IReadOnlyDictionary<SubjectKeyRef, SubjectKey> keys = request switch {
      { Refs: { } refs, Selector: null } => await server.Backend.GetManyAsync([.. refs.Select(static r => r.ToRef())], cancellationToken).ConfigureAwait(false),
      { Refs: null, Selector: { } selector } => await server.Backend.GetManyAsync(_closed(selector), cancellationToken).ConfigureAwait(false),
      _ => throw new ArgumentException("A get names either refs or a selector."),
    };
    return (_keysResponse(keys), keys.Count);
  }

  private static async ValueTask<(RefsResponse, int)> _describeAsync(CentralServer server, CentralCaller caller, SelectorRequest request, CancellationToken cancellationToken) {
    var refs = await server.Backend.DescribeAsync(request.Selector.ToSelector(), cancellationToken).ConfigureAwait(false);
    return (new RefsResponse([.. refs.Select(KeyRefWire.From)]), refs.Count);
  }

  private static async ValueTask<(RefsResponse, int)> _destroyAsync(CentralServer server, CentralCaller caller, SelectorRequest request, CancellationToken cancellationToken) {
    var selector = _closed(request.Selector);
    if (request.DryRun) {
      var preview = await server.Backend.PreviewDestroyAsync(selector, cancellationToken).ConfigureAwait(false);
      return (new RefsResponse([.. preview.Select(KeyRefWire.From)]), 0);
    }
    var audit = await server.Directory.BeginDestroyAsync(caller, selector, cancellationToken).ConfigureAwait(false);
    // The destroy names its audit record in the erasure it appends, in the destroy's own transaction, so the record and
    // the feed cannot disagree: a record whose completion below is lost still reads its removed keys from the feed.
    var removed = await server.Backend.DestroyAsync(selector, audit, cancellationToken).ConfigureAwait(false);
    await server.Directory.CompleteDestroyAsync(audit, removed, cancellationToken).ConfigureAwait(false);
    CentralLog.Destroyed(server.Logger, removed.Count, caller.Service, caller.Identity, audit);
    if (removed.Count > 0) {
      // #3066: after the commit, never before; not tied to the caller's request, and a failure never fails the destroy.
      await server.Notifier.AnnounceAsync(CancellationToken.None).ConfigureAwait(false);
    }
    return (new RefsResponse([.. removed.Select(KeyRefWire.From)]), removed.Count);
  }

  private static async ValueTask<(KeyVersionsResponse, int)> _versionsAsync(CentralServer server, CentralCaller caller, KeyRefsRequest request,
      CancellationToken cancellationToken) {
    var keys = await server.Backend.GetKeyVersionsAsync([.. request.Refs.Select(static r => r.ToRef())], cancellationToken).ConfigureAwait(false);
    return (new KeyVersionsResponse([.. keys.Select(static k => new KeyVersionsWire(KeyRefWire.From(k.Key), [.. k.Value.Select(VersionedKeyWire.From)]))]),
      keys.Sum(static k => k.Value.Count));
  }

  private static async ValueTask<(KeysResponse, int)> _rotateAsync(CentralServer server, CentralCaller caller, KeyRefsRequest request,
      CancellationToken cancellationToken) {
    var rotated = await server.Backend.RotateManyAsync([.. request.Refs.Select(static r => r.ToRef())], cancellationToken).ConfigureAwait(false);
    CentralLog.Rotated(server.Logger, rotated.Count, caller.Service, caller.Identity);
    return (_keysResponse(rotated), rotated.Count);
  }

  private static async ValueTask<(VersionsResponse, int)> _retireVersionsAsync(CentralServer server, CentralCaller caller, RetireVersionsRequest request,
      CancellationToken cancellationToken) {
    var retired = await server.Backend.RetireVersionsAsync([.. request.Versions.Select(static v => v.ToVersion())], request.DryRun, cancellationToken)
      .ConfigureAwait(false);
    if (!request.DryRun) {
      CentralLog.VersionsRetired(server.Logger, retired.Count, caller.Service, caller.Identity);
    }
    return (new VersionsResponse([.. retired.Select(KeyVersionWire.From)]), retired.Count);
  }

  private static async ValueTask<(ErasuresResponse, int)> _erasuresAsync(CentralServer server, CentralCaller caller, FeedQuery query, CancellationToken cancellationToken) {
    var erasures = await server.Backend.ReadErasuresAsync(query.After, query.Max, cancellationToken).ConfigureAwait(false);
    return (new ErasuresResponse([.. erasures.Select(ErasureWire.From)], 0), erasures.Sum(static e => e.Removed.Count));
  }

  // ?after= (a sequence, default 0) and ?max= (1 to MAX_ERASURES_PER_READ, default 100); anything else is answered 400 here.
  private static async ValueTask<FeedQuery?> _readFeedQueryAsync(HttpContext http) {
    var after = http.Request.Query["after"].ToString();
    var max = http.Request.Query["max"].ToString();
    long afterSequence = 0;
    var count = 100;
    if ((after.Length == 0 || (long.TryParse(after, System.Globalization.CultureInfo.InvariantCulture, out afterSequence) && afterSequence >= 0))
        && (max.Length == 0 || (int.TryParse(max, System.Globalization.CultureInfo.InvariantCulture, out count) && count > 0))) {
      return new FeedQuery(afterSequence, Math.Min(count, MAX_ERASURES_PER_READ));
    }
    await _errorAsync(http, StatusCodes.Status400BadRequest, BAD_REQUEST,
      "Read the feed with ?after= a sequence (0 or more) and ?max= a positive count.").ConfigureAwait(false);
    return null;
  }

  private static async ValueTask<(IndexKeysResponse, int)> _indexKeysAsync(CentralServer server, CentralCaller caller, IndexKeysRequest request, CancellationToken cancellationToken) {
    var keys = await server.Backend.GetOrCreateIndexKeysAsync(
      [.. request.Slices.Select(static s => new ProtectedIndexSlice(s.Class, s.Purpose))], cancellationToken).ConfigureAwait(false);
    return (new IndexKeysResponse([.. keys.Select(static k =>
      new IndexKeyWire(new IndexSliceWire(k.Key.DataClass, k.Key.Purpose), k.Value.DekId, k.Value.Version, k.Value.Material.ToArray()))]), keys.Count);
  }

  private static SubjectKeySelector _closed(SelectorWire wire) {
    var selector = wire.ToSelector();
    selector.ThrowIfOpen();
    return selector;
  }

  private static KeysResponse _keysResponse(IReadOnlyDictionary<SubjectKeyRef, SubjectKey> keys) =>
    new([.. keys.Select(static k => new KeyWire(KeyRefWire.From(k.Key), k.Value.DekId, k.Value.Version, k.Value.Material.ToArray()))]);

  // Every key route goes through here: a valid access token, every grant the operation needs, then the operation, whose
  // answer carries the erasure feed's head as it stands after it (#2852).
  private static RequestDelegate _keys<TRequest, TResponse>(
      string operation, string[] grants, Func<HttpContext, ValueTask<TRequest?>> read, JsonTypeInfo<TResponse> responseInfo,
      Func<CentralServer, CentralCaller, TRequest, CancellationToken, ValueTask<(TResponse Response, int Keys)>> handle,
      Func<TResponse, long, TResponse> withHead, Func<TRequest, bool>? writes = null) where TRequest : class =>
    async http => {
      var server = _server(http);
      await server.Directory.EnsureReadyAsync(http.RequestAborted).ConfigureAwait(false);
      var bearer = http.Request.Headers.Authorization.ToString();
      var caller = bearer.StartsWith("Bearer ", StringComparison.Ordinal)
        ? await server.Tokens.ValidateAsync(bearer["Bearer ".Length..].Trim(), http.RequestAborted).ConfigureAwait(false)
        : null;
      if (caller is null) {
        server.Metrics.Request("anonymous", operation, UNAUTHENTICATED);
        http.Response.Headers.WWWAuthenticate = "Bearer";
        await _errorAsync(http, StatusCodes.Status401Unauthorized, UNAUTHENTICATED, "A valid central-service access token is required.").ConfigureAwait(false);
        return;
      }
      if (grants.FirstOrDefault(g => !caller.Holds(g)) is { } missing) {
        server.Metrics.Request(caller.Service, operation, FORBIDDEN);
        CentralLog.Forbidden(server.Logger, operation, caller.Service, missing);
        await _errorAsync(http, StatusCodes.Status403Forbidden, FORBIDDEN, $"{caller.Service} lacks the {missing} grant {operation} needs.").ConfigureAwait(false);
        return;
      }
      var request = await read(http).ConfigureAwait(false);
      if (request is null) {
        server.Metrics.Request(caller.Service, operation, BAD_REQUEST);
        return;
      }
      // A destroy is a write: it follows the operating mode's rule for writes, as any other mutation does.
      if (writes?.Invoke(request) == true && !server.OperatingState.Can(OperatingCapabilities.COMMANDS_ACCEPT)) {
        server.Metrics.Request(caller.Service, operation, OPERATING_MODE);
        http.Response.Headers[OperatingModeHttpHandler.HEADER] = server.OperatingState.Mode;
        await _errorAsync(http, StatusCodes.Status503ServiceUnavailable, OPERATING_MODE,
          $"The central service is in {server.OperatingState.Mode}, which accepts no writes: destroys wait for a mode that does.").ConfigureAwait(false);
        return;
      }
      try {
        var (response, keys) = await handle(server, caller, request, http.RequestAborted).ConfigureAwait(false);
        var head = await server.Backend.GetErasureSequenceAsync(http.RequestAborted).ConfigureAwait(false);
        server.Metrics.Request(caller.Service, operation, OK, keys);
        await _writeAsync(http, StatusCodes.Status200OK, withHead(response, head), responseInfo).ConfigureAwait(false);
      } catch (ArgumentException ex) {
        server.Metrics.Request(caller.Service, operation, BAD_REQUEST);
        await _errorAsync(http, StatusCodes.Status400BadRequest, BAD_REQUEST, ex.Message).ConfigureAwait(false);
      }
    };

  private static async Task _enrollAsync(HttpContext http) {
    var request = await _readAsync(http, CentralJsonContext.Default.EnrollmentRequest).ConfigureAwait(false);
    if (request is null) {
      return;
    }
    try {
      var credential = await _server(http).Directory.EnrollAsync(request.Service, request.PublicKey, request.Grants, http.RequestAborted).ConfigureAwait(false);
      await _writeAsync(http, StatusCodes.Status201Created, new EnrollmentResponse(credential.Service, credential.CredentialId, credential.Grants),
        CentralJsonContext.Default.EnrollmentResponse).ConfigureAwait(false);
    } catch (ArgumentException ex) {
      await _errorAsync(http, StatusCodes.Status400BadRequest, BAD_REQUEST, ex.Message).ConfigureAwait(false);
    }
  }

  private static async Task _revokeAsync(HttpContext http) {
    var credentialId = Guid.Parse((string)http.Request.RouteValues["credentialId"]!, System.Globalization.CultureInfo.InvariantCulture);
    http.Response.StatusCode = await _server(http).Directory.RevokeAsync(credentialId, http.RequestAborted).ConfigureAwait(false)
      ? StatusCodes.Status204NoContent
      : StatusCodes.Status404NotFound;
  }

  private static async Task _mapIdentityAsync(HttpContext http) {
    var request = await _readAsync(http, CentralJsonContext.Default.ExternalIdentityRequest).ConfigureAwait(false);
    if (request is null) {
      return;
    }
    try {
      await _server(http).Directory.MapExternalIdentityAsync(request.Issuer, request.Subject, request.Service, http.RequestAborted).ConfigureAwait(false);
      http.Response.StatusCode = StatusCodes.Status204NoContent;
    } catch (ArgumentException ex) {
      await _errorAsync(http, StatusCodes.Status400BadRequest, BAD_REQUEST, ex.Message).ConfigureAwait(false);
    } catch (InvalidOperationException ex) {
      await _errorAsync(http, StatusCodes.Status400BadRequest, BAD_REQUEST, ex.Message).ConfigureAwait(false);
    }
  }

  private static async Task _unmapIdentityAsync(HttpContext http) {
    var issuer = http.Request.Query["issuer"].ToString();
    var subject = http.Request.Query["subject"].ToString();
    if (issuer.Length == 0 || subject.Length == 0) {
      await _errorAsync(http, StatusCodes.Status400BadRequest, BAD_REQUEST, "Name the identity: ?issuer=...&subject=...").ConfigureAwait(false);
      return;
    }
    http.Response.StatusCode = await _server(http).Directory.UnmapExternalIdentityAsync(issuer, subject, http.RequestAborted).ConfigureAwait(false)
      ? StatusCodes.Status204NoContent
      : StatusCodes.Status404NotFound;
  }

  private static async Task _destroysAsync(HttpContext http) {
    var limit = int.TryParse(http.Request.Query["limit"], System.Globalization.CultureInfo.InvariantCulture, out var asked) && asked > 0 ? asked : 100;
    var records = await _server(http).Directory.ReadDestroyAuditAsync(limit, http.RequestAborted).ConfigureAwait(false);
    List<DestroyRecordWire> listed = new(records.Count);
    foreach (var record in records) {
      listed.Add(DestroyRecordWire.From(record));
    }
    await _writeAsync(http, StatusCodes.Status200OK, listed, CentralServerJsonContext.Default.ListDestroyRecordWire).ConfigureAwait(false);
  }

  private static async Task _migrationStatusAsync(HttpContext http) {
    var report = await http.RequestServices.GetRequiredService<CentralKeyMigration>().StatusAsync(http.RequestAborted).ConfigureAwait(false);
    await _writeAsync(http, StatusCodes.Status200OK, report, CentralServerJsonContext.Default.KeyMigrationReport).ConfigureAwait(false);
  }

  private static async Task _migrateAsync(HttpContext http) {
    var request = await _readAsync(http, CentralServerJsonContext.Default.KeyMigrationRequest).ConfigureAwait(false);
    if (request is null) {
      return;
    }
    var max = request.Max ?? CentralKeyMigration.DEFAULT_BATCH;
    if (max <= 0) {
      await _errorAsync(http, StatusCodes.Status400BadRequest, BAD_REQUEST, "Name a batch of one key or more (max).").ConfigureAwait(false);
      return;
    }
    var server = _server(http);
    try {
      var report = await http.RequestServices.GetRequiredService<CentralKeyMigration>()
        .MigrateAsync(Math.Min(max, CentralKeyMigration.MAX_BATCH), request.After?.ToRef(), http.RequestAborted).ConfigureAwait(false);
      CentralLog.KeysRewrapped(server.Logger, report.Migrated, report.KeyEncryptionKeyId, report.Remaining);
      await _writeAsync(http, StatusCodes.Status200OK, report, CentralServerJsonContext.Default.KeyMigrationReport).ConfigureAwait(false);
    } catch (System.Security.Cryptography.CryptographicException ex) {
      CentralLog.KeyUnreadable(server.Logger, ex);
      await _errorAsync(http, StatusCodes.Status409Conflict, UNREADABLE_KEY, $"A key could not be unwrapped by any configured key backend: {ex.Message} "
        + "Configure the backend that wrapped it (it stays readable beside the one keys are wrapped under) and run the migration again.").ConfigureAwait(false);
    }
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
    await _errorAsync(http, StatusCodes.Status400BadRequest, BAD_REQUEST, "The body is not this endpoint's JSON request.").ConfigureAwait(false);
    return null;
  }

  private static async Task _writeAsync<T>(HttpContext http, int status, T value, JsonTypeInfo<T> info) {
    http.Response.StatusCode = status;
    http.Response.ContentType = "application/json";
    await JsonSerializer.SerializeAsync(http.Response.Body, value, info, http.RequestAborted).ConfigureAwait(false);
  }

  private static Task _errorAsync(HttpContext http, int status, string error, string message) =>
    _writeAsync(http, status, new ErrorResponse(error, message), CentralJsonContext.Default.ErrorResponse);
}

/// <summary>A read of the erasure feed: the erasures after <paramref name="After"/>, at most <paramref name="Max"/>.</summary>
internal sealed record FeedQuery(long After, int Max) {
  /// <summary>The sequence endpoint's request: it takes none.</summary>
  internal static FeedQuery None { get; } = new(0, 1);
}
