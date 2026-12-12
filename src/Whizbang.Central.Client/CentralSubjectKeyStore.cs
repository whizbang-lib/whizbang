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
/// <para>
/// <b>The erasure feed.</b> The feed is read from the central service like the keys, and every key response carries the
/// feed's head, which the store hands to <see cref="ErasureSequenceSeen"/>: the registration wires it to the service's
/// <see cref="SubjectErasureFollower"/>, so an erasure is pulled with the service's next key call instead of at its next
/// poll. A feed the central service does not answer for is unavailable, never an empty feed.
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

  /// <summary>
  /// Called with the erasure feed's head each answer carries (#2852); the registration hands it to the service's
  /// <see cref="SubjectErasureFollower.SequenceSeen"/>. <see langword="null"/> ignores it.
  /// </summary>
  /// <docs>fundamentals/security/central-service#the-erasure-feed</docs>
  /// <tests>tests/Whizbang.Central.Client.Tests/CentralSubjectKeyStoreTests.cs</tests>
  public Action<long>? ErasureSequenceSeen { get; init; }

  /// <inheritdoc />
  /// <remarks>Needs <c>keys:read</c>. A central service that does not answer is unavailable, never a head of 0.</remarks>
  public async ValueTask<long> GetErasureSequenceAsync(CancellationToken cancellationToken = default) =>
    (await _getAsync(CentralRoutes.ERASURE_SEQUENCE, CentralJsonContext.Default.ErasureSequenceResponse, cancellationToken)
      .ConfigureAwait(false)).ErasureSequence;

  /// <inheritdoc />
  /// <remarks>Needs <c>keys:read</c>. A central service that does not answer is unavailable, never an empty page.</remarks>
  public async ValueTask<IReadOnlyList<SubjectErasure>> ReadErasuresAsync(long afterSequence, int max, CancellationToken cancellationToken = default) {
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(max);
    var query = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{CentralRoutes.ERASURES}?after={afterSequence}&max={max}");
    var response = await _getAsync(query, CentralJsonContext.Default.ErasuresResponse, cancellationToken).ConfigureAwait(false);
    return [.. response.Erasures.Select(static e => e.ToErasure())];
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
    var response = await _callAsync(_route(selector, CentralRoutes.GET, CentralRoutes.GET_AGED), new SelectorRequest(SelectorWire.From(selector)),
      CentralJsonContext.Default.SelectorRequest, CentralJsonContext.Default.KeysResponse, cancellationToken).ConfigureAwait(false);
    return _keys(response);
  }

  /// <inheritdoc />
  public async ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(selector);
    var response = await _callAsync(_route(selector, CentralRoutes.DESCRIBE, CentralRoutes.DESCRIBE_AGED), new SelectorRequest(SelectorWire.From(selector)),
      CentralJsonContext.Default.SelectorRequest, CentralJsonContext.Default.RefsResponse, cancellationToken).ConfigureAwait(false);
    return [.. response.Refs.Select(static r => r.ToRef())];
  }

  /// <inheritdoc />
  public async ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(
      SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(selector);
    selector.ThrowIfOpen();
    var response = await _callAsync(_route(selector, CentralRoutes.DESTROY, CentralRoutes.DESTROY_AGED), new SelectorRequest(SelectorWire.From(selector), dryRun),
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

  /// <inheritdoc />
  /// <remarks>
  /// The bound travels with the selector and the central service applies it in its key database (#3009). A selector that
  /// carries one is sent on a route only a central service that applies it serves, so an earlier one refuses the call
  /// rather than drop the bound.
  /// </remarks>
  /// <tests>tests/Whizbang.Central.Client.Tests/CentralSubjectKeyStoreTests.cs:ASelectorsAgeBoundAndOrigin_TravelWithIt_OnRoutesOnlyAServiceThatAppliesTheBoundServesAsync</tests>
  /// <tests>tests/Whizbang.Central.Integration.Tests/CentralRetentionTests.cs</tests>
  public bool SupportsCreatedBefore => true;

  /// <inheritdoc />
  /// <remarks>Needs <c>keys:read</c>, as a read does (#3089).</remarks>
  /// <tests>tests/Whizbang.Central.Integration.Tests/CentralRetentionTests.cs</tests>
  public async ValueTask<IReadOnlyDictionary<SubjectKeyRef, IReadOnlyList<SubjectKey>>> GetKeyVersionsAsync(
      IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(refs);
    if (refs.Count == 0) {
      return new Dictionary<SubjectKeyRef, IReadOnlyList<SubjectKey>>();
    }
    var response = await _callAsync(CentralRoutes.VERSIONS, _refs(refs), CentralJsonContext.Default.KeyRefsRequest,
      CentralJsonContext.Default.KeyVersionsResponse, cancellationToken).ConfigureAwait(false);
    return response.Keys.ToDictionary(static k => k.Ref.ToRef(), static k => (IReadOnlyList<SubjectKey>)[.. k.Versions.Select(static v => v.ToKey())]);
  }

  /// <inheritdoc />
  /// <remarks>Needs <c>keys:destroy</c>: a rotation is part of answering a suspected compromise (#3089).</remarks>
  /// <tests>tests/Whizbang.Central.Integration.Tests/CentralRetentionTests.cs</tests>
  public async ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> RotateManyAsync(
      IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(refs);
    var response = await _callAsync(CentralRoutes.ROTATE, _refs(refs), CentralJsonContext.Default.KeyRefsRequest,
      CentralJsonContext.Default.KeysResponse, cancellationToken).ConfigureAwait(false);
    return _keys(response);
  }

  /// <inheritdoc />
  /// <remarks>Needs <c>keys:destroy</c>: a retired version is destroyed (#3089).</remarks>
  /// <tests>tests/Whizbang.Central.Integration.Tests/CentralRetentionTests.cs</tests>
  public async ValueTask<IReadOnlyList<SubjectKeyVersion>> RetireVersionsAsync(
      IReadOnlyCollection<SubjectKeyVersion> versions, bool dryRun = false, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(versions);
    var response = await _callAsync(CentralRoutes.RETIRE_VERSIONS,
      new RetireVersionsRequest([.. versions.Distinct().Select(KeyVersionWire.From)], dryRun), CentralJsonContext.Default.RetireVersionsRequest,
      CentralJsonContext.Default.VersionsResponse, cancellationToken).ConfigureAwait(false);
    return [.. response.Versions.Select(static v => v.ToVersion())];
  }

  // The route of a selector operation: the aged one when the selector carries an age bound.
  private static string _route(SubjectKeySelector selector, string plain, string aged) => selector.CreatedBefore is null ? plain : aged;

  private static KeyRefsRequest _refs(IReadOnlyCollection<SubjectKeyRef> refs) => new([.. refs.Distinct().Select(KeyRefWire.From)]);

  private static Dictionary<SubjectKeyRef, SubjectKey> _keys(KeysResponse response) =>
    response.Keys.ToDictionary(static k => k.Ref.ToRef(), static k => new SubjectKey(k.DekId, k.Version, k.Material));

  private Task<TResponse> _callAsync<TRequest, TResponse>(
      string path, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo,
      CancellationToken cancellationToken) where TResponse : class, IErasureSequenced =>
    _sendAsync(path, (client, token, ct) => CentralHttp.PostAsync(client, path, request, requestInfo, responseInfo, token, ct), cancellationToken);

  private Task<TResponse> _getAsync<TResponse>(string pathAndQuery, JsonTypeInfo<TResponse> responseInfo, CancellationToken cancellationToken)
      where TResponse : class, IErasureSequenced =>
    _sendAsync(pathAndQuery, (client, token, ct) => CentralHttp.GetAsync(client, pathAndQuery, responseInfo, token, ct), cancellationToken);

  // One call: with the cached token, and once more with a new one when the central service refuses it. An answer hands
  // the feed's head it carries on.
  private async Task<TResponse> _sendAsync<TResponse>(
      string path, Func<HttpClient, string, CancellationToken, Task<CentralReply<TResponse>>> send, CancellationToken cancellationToken)
      where TResponse : class, IErasureSequenced {
    var client = _httpClients.CreateClient(CentralRoutes.HTTP_CLIENT);
    var token = await _tokens.GetAccessTokenAsync(refresh: false, cancellationToken).ConfigureAwait(false);
    var reply = await send(client, token, cancellationToken).ConfigureAwait(false);
    if (reply.Status == HttpStatusCode.Unauthorized) {
      token = await _tokens.GetAccessTokenAsync(refresh: true, cancellationToken).ConfigureAwait(false);
      reply = await send(client, token, cancellationToken).ConfigureAwait(false);
    }
    var value = reply switch {
      { Value: { } answered } => answered,
      { Status: HttpStatusCode.BadRequest } => throw new ArgumentException($"The central service refused the request: {reply.Refusal}."),
      _ => throw new CentralAccessDeniedException($"The central service refused {path}: {reply.Refusal}."),
    };
    ErasureSequenceSeen?.Invoke(value.ErasureSequence);
    return value;
  }
}
