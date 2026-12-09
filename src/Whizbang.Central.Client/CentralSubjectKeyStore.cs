// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Text.Json.Serialization.Metadata;
using Whizbang.Core.DataProtection;

namespace Whizbang.Central.Client;

/// <summary>
/// The <see cref="ISubjectKeyStore"/> of a service that reaches its keys through the central service (#2852): every
/// operation is one batched, authenticated HTTP/2 call. Only the central service talks to the key backend, so this service
/// holds no backend credential.
/// </summary>
/// <remarks>
/// <para>
/// <b>Unavailable is not erased.</b> A key is erased only when the central service answers that it does not exist. When the
/// central service does not answer (no connection, a timeout, a server error) every operation throws
/// <see cref="CentralServiceUnavailableException"/> and never returns an empty result, so a write of a protected value fails
/// rather than store plaintext, and a read holds its stream rather than redact it.
/// </para>
/// <para>
/// A refused token is refreshed once and the call repeated; a second refusal, or a missing grant, is
/// <see cref="CentralAccessDeniedException"/>.
/// </para>
/// </remarks>
/// <docs>fundamentals/security/central-service#the-client</docs>
/// <tests>tests/Whizbang.Central.Client.Tests/CentralSubjectKeyStoreTests.cs</tests>
public sealed class CentralSubjectKeyStore : ISubjectKeyStore {
  private readonly IHttpClientFactory _httpClients;
  private readonly ICentralTokenSource _tokens;

  /// <summary>Creates the store.</summary>
  /// <param name="httpClients">Creates the central-service HTTP client.</param>
  /// <param name="tokens">The access tokens.</param>
  public CentralSubjectKeyStore(IHttpClientFactory httpClients, ICentralTokenSource tokens) {
    ArgumentNullException.ThrowIfNull(httpClients);
    ArgumentNullException.ThrowIfNull(tokens);
    _httpClients = httpClients;
    _tokens = tokens;
  }

  /// <inheritdoc />
  public async ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetOrCreateManyAsync(
      IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(refs);
    if (refs.Count == 0) {
      return new Dictionary<SubjectKeyRef, SubjectKey>();
    }
    var response = await _callAsync(CentralRoutes.GET_OR_CREATE, _refs(refs), CentralJsonContext.Default.KeyRefsRequest,
      CentralJsonContext.Default.KeysResponse, cancellationToken).ConfigureAwait(false);
    return _keys(response);
  }

  /// <inheritdoc />
  public async ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(
      IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(refs);
    if (refs.Count == 0) {
      return new Dictionary<SubjectKeyRef, SubjectKey>();
    }
    var response = await _callAsync(CentralRoutes.GET, _refs(refs), CentralJsonContext.Default.KeyRefsRequest,
      CentralJsonContext.Default.KeysResponse, cancellationToken).ConfigureAwait(false);
    return _keys(response);
  }

  /// <inheritdoc />
  /// <remarks>The central service refuses a fully open selector here: handing out every key it holds is never a warm-up.</remarks>
  public async ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(
      SubjectKeySelector selector, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(selector);
    selector.ThrowIfOpen();
    var response = await _callAsync(CentralRoutes.GET, new SelectorRequest(SelectorWire.From(selector)),
      CentralJsonContext.Default.SelectorRequest, CentralJsonContext.Default.KeysResponse, cancellationToken).ConfigureAwait(false);
    return _keys(response);
  }

  /// <inheritdoc />
  public async ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(selector);
    var response = await _callAsync(CentralRoutes.DESCRIBE, new SelectorRequest(SelectorWire.From(selector)),
      CentralJsonContext.Default.SelectorRequest, CentralJsonContext.Default.RefsResponse, cancellationToken).ConfigureAwait(false);
    return [.. response.Refs.Select(static r => r.ToRef())];
  }

  /// <inheritdoc />
  public async ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(
      SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(selector);
    selector.ThrowIfOpen();
    var response = await _callAsync(CentralRoutes.DESTROY, new SelectorRequest(SelectorWire.From(selector), dryRun),
      CentralJsonContext.Default.SelectorRequest, CentralJsonContext.Default.RefsResponse, cancellationToken).ConfigureAwait(false);
    return [.. response.Refs.Select(static r => r.ToRef())];
  }

  /// <inheritdoc />
  public async ValueTask<IReadOnlyDictionary<ProtectedIndexSlice, SubjectKey>> GetOrCreateIndexKeysAsync(
      IReadOnlyCollection<ProtectedIndexSlice> slices, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(slices);
    var response = await _callAsync(CentralRoutes.INDEX_KEYS,
      new IndexKeysRequest([.. slices.Distinct().Select(static s => new IndexSliceWire(s.DataClass, s.Purpose))]),
      CentralJsonContext.Default.IndexKeysRequest, CentralJsonContext.Default.IndexKeysResponse, cancellationToken).ConfigureAwait(false);
    return response.Keys.ToDictionary(
      static k => new ProtectedIndexSlice(k.Slice.Class, k.Slice.Purpose), static k => new SubjectKey(k.DekId, k.Version, k.Material));
  }

  private static KeyRefsRequest _refs(IReadOnlyCollection<SubjectKeyRef> refs) => new([.. refs.Distinct().Select(KeyRefWire.From)]);

  private static Dictionary<SubjectKeyRef, SubjectKey> _keys(KeysResponse response) =>
    response.Keys.ToDictionary(static k => k.Ref.ToRef(), static k => new SubjectKey(k.DekId, k.Version, k.Material));

  // One call: with the cached token, and once more with a new one when the central service refuses it.
  private async Task<TResponse> _callAsync<TRequest, TResponse>(
      string path, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo,
      CancellationToken cancellationToken) where TResponse : class {
    var client = _httpClients.CreateClient(CentralRoutes.HTTP_CLIENT);
    var token = await _tokens.GetAccessTokenAsync(refresh: false, cancellationToken).ConfigureAwait(false);
    var reply = await CentralHttp.PostAsync(client, path, request, requestInfo, responseInfo, token, cancellationToken).ConfigureAwait(false);
    if (reply.Status == HttpStatusCode.Unauthorized) {
      token = await _tokens.GetAccessTokenAsync(refresh: true, cancellationToken).ConfigureAwait(false);
      reply = await CentralHttp.PostAsync(client, path, request, requestInfo, responseInfo, token, cancellationToken).ConfigureAwait(false);
    }
    return reply switch {
      { Value: { } value } => value,
      { Status: HttpStatusCode.BadRequest } => throw new ArgumentException($"The central service refused the request: {reply.Refusal}."),
      _ => throw new CentralAccessDeniedException($"The central service refused {path}: {reply.Refusal}."),
    };
  }
}
