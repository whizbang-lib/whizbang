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

  /// <summary>
  /// The names of the clients that are Whizbang's own infrastructure rather than outbound effects (#2852), such as the
  /// central key store's: no operating mode holds or suppresses them, because a service that still processes anything
  /// needs them. Set with <see cref="OperatingModeHttpClientBuilderExtensions.AsWhizbangInfrastructure"/>.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeHttpFilterTests.cs</tests>
  /// <docs>operations/operating-mode/app-hooks#infrastructure-clients</docs>
  public HashSet<string> InfrastructureClients { get; } = new(StringComparer.Ordinal);

  /// <summary>Whether the client named <paramref name="clientName"/> is infrastructure, which the operating state never gates.</summary>
  /// <param name="clientName">The client's name (empty for the default client).</param>
  /// <returns>Whether it is infrastructure.</returns>
  /// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeHttpFilterTests.cs</tests>
  /// <docs>operations/operating-mode/app-hooks#infrastructure-clients</docs>
  public bool IsInfrastructure(string? clientName) => InfrastructureClients.Contains(clientName ?? string.Empty);
}

/// <summary>
/// Gates every client <c>IHttpClientFactory</c> creates (#2714): a request is sent only when the client's capability
/// allows it (whizbang.external, unless the client is mapped with
/// <see cref="OperatingModeHttpClientBuilderExtensions.RequiresCapability"/>). A client marked as Whizbang's own
/// infrastructure (<see cref="OperatingModeHttpClientBuilderExtensions.AsWhizbangInfrastructure"/>, #2852) is not gated. Registered by the operating state, so a new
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
      if (_options.IsInfrastructure(builder.Name)) {
        return;
      }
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

  /// <summary>
  /// Marks this client as Whizbang's own infrastructure (#2852): the operating state's filter adds no gate to it, so no
  /// mode holds or suppresses its requests. Reserved for what a service needs to process anything at all, such as the
  /// central key store; an application's outbound calls stay gated.
  /// </summary>
  /// <param name="builder">The client's builder.</param>
  /// <returns>The same builder.</returns>
  /// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeHttpFilterTests.cs</tests>
  /// <docs>operations/operating-mode/app-hooks#infrastructure-clients</docs>
  public static IHttpClientBuilder AsWhizbangInfrastructure(this IHttpClientBuilder builder) {
    ArgumentNullException.ThrowIfNull(builder);
    var name = builder.Name;
    builder.Services.AddWhizbangOperatingState();
    builder.Services.Configure<OperatingModeHttpOptions>(options => options.InfrastructureClients.Add(name));
    return builder;
  }
}
