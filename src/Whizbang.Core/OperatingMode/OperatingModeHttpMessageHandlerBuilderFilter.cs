// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace Whizbang.Core.OperatingMode;

/// <summary>Which named <c>IHttpClientFactory</c> clients are governed by a capability of their own (#2714).</summary>
/// <docs>operations/operating-mode/app-hooks#http-egress-filter</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeHttpFilterTests.cs</tests>
public sealed class OperatingModeHttpOptions {
  /// <summary>Client name to capability; a client not named here is governed by <see cref="OperatingCapabilities.EXTERNAL"/>.</summary>
  public Dictionary<string, string> ClientCapabilities { get; } = new(StringComparer.Ordinal);

  /// <summary>The capability that governs the client named <paramref name="clientName"/>.</summary>
  /// <param name="clientName">The client's name (empty for the default client).</param>
  /// <returns>Its capability.</returns>
  public string CapabilityOf(string? clientName) =>
    ClientCapabilities.GetValueOrDefault(clientName ?? string.Empty) ?? OperatingCapabilities.EXTERNAL;
}

/// <summary>
/// Gates every client <c>IHttpClientFactory</c> creates (#2714): a request is sent only when the client's capability
/// allows it (whizbang.external, unless the client is mapped with
/// <see cref="OperatingModeHttpClientBuilderExtensions.RequiresCapability"/>). Registered by the operating state, so a new
/// client is gated without anyone remembering to: default-deny, since whizbang.external suppresses in Isolated.
/// </summary>
/// <param name="gate">The external-effect gate.</param>
/// <param name="options">The client-to-capability map.</param>
/// <docs>operations/operating-mode/app-hooks#http-egress-filter</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeHttpFilterTests.cs</tests>
public sealed class OperatingModeHttpMessageHandlerBuilderFilter(ExternalEffectGate gate, IOptions<OperatingModeHttpOptions> options)
    : IHttpMessageHandlerBuilderFilter {
  private readonly ExternalEffectGate _gate = gate ?? throw new ArgumentNullException(nameof(gate));
  private readonly OperatingModeHttpOptions _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;

  /// <inheritdoc />
  public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) {
    ArgumentNullException.ThrowIfNull(next);
    return builder => {
      next(builder);
      // First, so the operating state is decided before any retry or other handler the client adds.
      builder.AdditionalHandlers.Insert(0, new OperatingModeHttpHandler(_gate, _options.CapabilityOf(builder.Name)));
    };
  }
}

/// <summary>
/// One client's gate (#2714): under Allow (or an allowlist that accepts the request's host) the request is sent; under
/// Suppress (or a refused host) it is not, and the caller gets a 503 with the <see cref="HEADER"/> header and a ledger row;
/// under Substitute the substitute's <see cref="HttpResponseMessage"/> is returned (a 503 when it returns none); under
/// Hold it throws <see cref="CapabilityHeldException"/>; under Deny, <see cref="CapabilityDeniedException"/>.
/// </summary>
/// <docs>operations/operating-mode/app-hooks#http-egress-filter</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeHttpFilterTests.cs</tests>
public sealed class OperatingModeHttpHandler : DelegatingHandler {
  /// <summary>
  /// The header a request the operating state did not send carries in its synthetic response: the capability's outcome
  /// that stopped it (for example <c>Suppress</c>), not the operating mode's name.
  /// </summary>
  public const string HEADER = "X-Whizbang-Operating-Mode";

  private readonly IExternalEffectGate _gate;

  /// <summary>Creates the handler.</summary>
  /// <param name="gate">The gate.</param>
  /// <param name="capability">The capability the client's requests need.</param>
  public OperatingModeHttpHandler(IExternalEffectGate gate, string capability) {
    ArgumentNullException.ThrowIfNull(gate);
    ArgumentException.ThrowIfNullOrWhiteSpace(capability);
    _gate = gate;
    Capability = capability;
  }

  /// <summary>The capability the client's requests need.</summary>
  public string Capability { get; }

  /// <inheritdoc />
  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(request);
    var host = request.RequestUri?.Host ?? string.Empty;
    var outcome = await _gate.RunAsync(Capability, host, ct => base.SendAsync(request, ct), cancellationToken).ConfigureAwait(false);
    if (outcome.Value is { } response) {
      return response;
    }
    var notSent = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) {
      RequestMessage = request,
      ReasonPhrase = "Not sent: " + Capability + " is " + outcome.Outcome + " in the current operating mode",
    };
    notSent.Headers.Add(HEADER, outcome.Outcome.ToString());
    return notSent;
  }
}

/// <summary>Maps a named HTTP client to a capability of its own (#2714).</summary>
/// <docs>operations/operating-mode/app-hooks#http-egress-filter</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeHttpFilterTests.cs</tests>
public static class OperatingModeHttpClientBuilderExtensions {
  /// <summary>
  /// Governs every request of this client by <paramref name="capability"/> instead of whizbang.external. Declare the
  /// capability with <see cref="OperatingModeServiceCollectionExtensions.AddOperatingCapability"/>.
  /// </summary>
  /// <param name="builder">The client's builder.</param>
  /// <param name="capability">The capability.</param>
  /// <returns>The same builder.</returns>
  public static IHttpClientBuilder RequiresCapability(this IHttpClientBuilder builder, string capability) {
    ArgumentNullException.ThrowIfNull(builder);
    ArgumentException.ThrowIfNullOrWhiteSpace(capability);
    var name = builder.Name;
    builder.Services.AddWhizbangOperatingState();
    builder.Services.Configure<OperatingModeHttpOptions>(options => options.ClientCapabilities[name] = capability);
    return builder;
  }
}
