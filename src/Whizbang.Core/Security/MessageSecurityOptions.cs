// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Security;

/// <summary>
/// Configuration options for message security context establishment.
/// </summary>
/// <remarks>
/// Default configuration follows the principle of least privilege:
/// - AllowAnonymous is false by default (must explicitly opt-in)
/// - ValidateCredentials is true by default (reserved for signed-scope verification; no effect today)
/// - PropagateToOutgoingMessages is true by default
/// </remarks>
/// <docs>fundamentals/security/message-security#configuration</docs>
/// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Security/MessageSecurityOptionsTests.cs</tests>
/// <example>
/// services.AddWhizbangMessageSecurity(options => {
///   // Must explicitly opt-in to allow anonymous messages
///   options.AllowAnonymous = false; // This is the default
///
///   // Exempt specific message types (explicit registration, no reflection)
///   options.ExemptMessageTypes.Add(typeof(HealthCheckMessage));
///   options.ExemptMessageTypes.Add(typeof(SystemDiagnosticMessage));
///
///   // Adjust timeout for slow token validation
///   options.Timeout = TimeSpan.FromSeconds(10);
/// });
/// </example>
public sealed class MessageSecurityOptions {
  /// <summary>
  /// When true, allows messages without security context to be processed.
  /// DEFAULT: FALSE (least privilege - must explicitly enable).
  /// </summary>
  /// <remarks>
  /// <para>Setting this to true allows messages through even when no extractor
  /// can establish a security context. The IScopeContextAccessor.Current
  /// will be null or contain an empty context.</para>
  ///
  /// <para>Consider using ExemptMessageTypes instead for specific message types
  /// that don't require security (e.g., health checks).</para>
  /// </remarks>
  public bool AllowAnonymous { get; set; }

  /// <summary>
  /// When true, a dispatch handled in this process (send, publish, local invoke, batch or cascade) is
  /// refused up front when the caller has no security context, before any handler runs or anything is
  /// written. DEFAULT: FALSE.
  /// </summary>
  /// <remarks>
  /// <para>By default an in-process dispatch is trusted like a mediator call: it runs whether or not the
  /// caller has a context, and the lifecycle stages after its handler do not refuse it either (a refusal
  /// after the handler ran would protect nothing, #1419). A message that arrives from a transport is still
  /// refused under <see cref="AllowAnonymous"/> = false, whatever this setting says.</para>
  /// <para>Framework control-plane messages and system events are exempt, as they are on receive.</para>
  /// </remarks>
  /// <docs>fundamentals/security/message-security#local-dispatch</docs>
  public bool RequireContextForLocalDispatch { get; set; }

  /// <summary>
  /// When true, logs security context establishment for audit.
  /// DEFAULT: TRUE.
  /// </summary>
  public bool EnableAuditLogging { get; set; } = true;

  /// <summary>
  /// Reserved: the switch for verifying signed scope on incoming messages, which is planned and not yet
  /// available. It has NO effect today. DEFAULT: TRUE.
  /// </summary>
  /// <remarks>
  /// <para>No built-in extractor reads this setting. The default hop extractor
  /// (<see cref="Extractors.MessageHopSecurityExtractor"/>) trusts the scope carried on a message as written: tenant,
  /// user, roles, permissions and principals are not signed, so anyone who can write to the transport or to the
  /// outbox and inbox tables can set them. Transport and database write access is the trust boundary; restrict it
  /// accordingly.</para>
  /// <para>When signed scope ships, this becomes the switch that makes receivers verify it, so leave it at its
  /// default. A custom <see cref="ISecurityContextExtractor"/> that validates its own credentials (a token in the
  /// payload, for example) may read it to decide whether to validate.</para>
  /// </remarks>
  /// <docs>fundamentals/security/message-security#trust-boundary</docs>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Security/MessageHopSecurityExtractorTests.cs:ExtractAsync_ValidateCredentialsIsReserved_TheExtractionIsTheSameEitherWayAsync</tests>
  public bool ValidateCredentials { get; set; } = true;

  /// <summary>
  /// Maximum time to wait for security context establishment.
  /// DEFAULT: 5 seconds.
  /// </summary>
  /// <remarks>
  /// This timeout covers the entire extraction process, including all
  /// extractors that may be tried in priority order. Consider increasing
  /// this if your extractors perform external validation calls.
  /// </remarks>
  public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(5);

  /// <summary>
  /// Message types exempt from security requirements.
  /// Must use explicit type registration (AOT compatible).
  /// </summary>
  /// <remarks>
  /// Exempt messages bypass the entire security context establishment process.
  /// The extractors are not called, and no context is established.
  /// Use this for infrastructure messages like health checks.
  /// </remarks>
  /// <example>
  /// options.ExemptMessageTypes.Add(typeof(HealthCheckMessage));
  /// </example>
  public HashSet<Type> ExemptMessageTypes { get; } = [];

  /// <summary>
  /// When true, propagates security context to cascaded/outgoing messages.
  /// DEFAULT: TRUE.
  /// </summary>
  /// <remarks>
  /// When enabled, the established security context is automatically
  /// included in MessageHop.Scope (via ScopeDelta) for outgoing messages,
  /// allowing downstream services to inherit the caller's identity.
  /// </remarks>
  public bool PropagateToOutgoingMessages { get; set; } = true;
}
