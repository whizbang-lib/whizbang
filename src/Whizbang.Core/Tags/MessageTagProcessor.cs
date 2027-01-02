// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Attributes;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;

namespace Whizbang.Core.Tags;

/// <summary>
/// Orchestrates the execution of message tag hooks.
/// Invokes registered hooks in priority order for tagged messages.
/// </summary>
/// <remarks>
/// <para>
/// The processor resolves hooks from <see cref="TagOptions"/> and executes them
/// in ascending priority order. Lower priority values execute first (-100 → 500).
/// </para>
/// <para>
/// Hooks can optionally modify the payload by returning a new <see cref="JsonElement"/>.
/// Modified payloads are passed to subsequent hooks in the chain.
/// </para>
/// </remarks>
/// <docs>fundamentals/messages/message-tags#processing</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Tags/MessageTagProcessorTests.cs</tests>
public sealed class MessageTagProcessor : IMessageTagProcessor {
  /// <summary>
  /// Groups tag processing parameters that travel together through the processing pipeline.
  /// </summary>
  private readonly record struct TagProcessingContext(
    object Message,
    Type MessageType,
    LifecycleStage Stage,
    IScopeContext? Scope,
    MessageChanges Changes);

  private const string METRIC_STAGE = "stage";

  private readonly TagOptions _options;
  private readonly Func<Type, object?>? _hookResolver;
  private readonly IServiceScopeFactory? _scopeFactory;
  private readonly LifecycleMetrics? _metrics;

  // Lazy-resolved logger for diagnostic tracing (avoids constructor changes)
#pragma warning disable S4487 // Backing field for Logger lazy property
  private ILogger? _logger;
#pragma warning restore S4487
#pragma warning disable IDE1006 // Naming rule — Logger is a property, not field
  private ILogger Logger => _logger ??= _scopeFactory?.CreateScope().ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger("Whizbang.Core.Tags.MessageTagProcessor") ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

  /// <summary>
  /// Creates a new message tag processor.
  /// </summary>
  /// <param name="options">Tag options containing hook registrations.</param>
  /// <param name="hookResolver">Optional resolver for hook instances. If null, hooks are not invoked.</param>
  public MessageTagProcessor(TagOptions options, Func<Type, object?>? hookResolver = null) {
    ArgumentNullException.ThrowIfNull(options);
    _options = options;
    _hookResolver = hookResolver;
  }

  /// <summary>
  /// Creates a new message tag processor with scope factory for resolving scoped hooks.
  /// </summary>
  /// <param name="options">Tag options containing hook registrations.</param>
  /// <param name="scopeFactory">Service scope factory for creating scopes to resolve hooks.</param>
  /// <remarks>
  /// Use this constructor when the processor is registered as Singleton but hooks need to be Scoped
  /// (e.g., for accessing DbContext). A new scope is created for each ProcessTagsAsync call.
  /// </remarks>
  public MessageTagProcessor(TagOptions options, IServiceScopeFactory scopeFactory) {
    ArgumentNullException.ThrowIfNull(options);
    _options = options;
    ArgumentNullException.ThrowIfNull(scopeFactory);
    _scopeFactory = scopeFactory;
  }

  /// <summary>
  /// Creates a processor that resolves scoped hooks and records the tag hook instruments on
  /// <paramref name="metrics"/> (#3500). This is the processor the library registers, with the host's lifecycle
  /// metrics when it has them, so the instruments are recorded without the host wiring anything.
  /// </summary>
  /// <param name="options">Tag options containing hook registrations.</param>
  /// <param name="scopeFactory">Service scope factory for creating scopes to resolve hooks.</param>
  /// <param name="metrics">Where hook invocations and tag processing are recorded, or null to record nothing.</param>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Tags/MessageTagProcessorMetricsTests.cs:RegisteredProcessor_RecordsOnTheHostsLifecycleMetricsAsync</tests>
  public MessageTagProcessor(TagOptions options, IServiceScopeFactory scopeFactory, LifecycleMetrics? metrics)
      : this(options, scopeFactory) {
    _metrics = metrics;
  }

  /// <summary>
  /// Creates a processor with the diagnostic logger supplied directly.
  /// </summary>
  /// <remarks>
  /// The lazy <c>Logger</c> resolves through the scope factory, so a processor built without one
  /// logs to a no-op sink. That makes two of the diagnostics unobservable through the public
  /// constructors — the "no hook resolver or scope factory" line and the "using direct hook
  /// resolver" line both require <c>scopeFactory</c> to be null. Those two lines are the only
  /// explanation an operator gets for tag hooks that silently never ran, which is exactly the
  /// question this logging exists to answer, so the seam is here rather than the lines untested.
  /// </remarks>
  internal MessageTagProcessor(
      TagOptions options,
      ILogger logger,
      Func<Type, object?>? hookResolver,
      IServiceScopeFactory? scopeFactory,
      LifecycleMetrics? metrics = null) {
    ArgumentNullException.ThrowIfNull(options);
    _options = options;
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
    _hookResolver = hookResolver;
    _scopeFactory = scopeFactory;
    _metrics = metrics;
  }

  /// <inheritdoc />
  public ValueTask ProcessTagsAsync(
      object message,
      Type messageType,
      LifecycleStage stage,
      IScopeContext? scope = null,
      CancellationToken ct = default) =>
    ProcessTagsAsync(message, messageType, stage, scope, changes: null, ct);

  /// <inheritdoc />
  public async ValueTask ProcessTagsAsync(
      object message,
      Type messageType,
      LifecycleStage stage,
      IScopeContext? scope,
      MessageChanges? changes,
      CancellationToken ct = default) {
#pragma warning disable CA1848 // Diagnostic logging - performance not critical
    if (Logger.IsEnabled(LogLevel.Debug)) {
      Logger.LogDebug("[TAG PROCESSOR] ProcessTagsAsync called for {MessageType} at stage {Stage}", TypeNameFormatter.ForLog(messageType), stage);
    }

    // Early return if no hook resolver or scope factory configured
    if (_hookResolver is null && _scopeFactory is null) {
      if (Logger.IsEnabled(LogLevel.Debug)) {
        Logger.LogDebug("[TAG PROCESSOR] No hook resolver or scope factory - returning early");
      }
      return;
    }

    // Early return if no tags registered for this message type
    // Check before creating scope to avoid unnecessary scope creation
    var tags = MessageTagRegistry.GetTagsFor(messageType).ToList();
    if (Logger.IsEnabled(LogLevel.Debug)) {
      Logger.LogDebug("[TAG PROCESSOR] Found {TagCount} tag registrations for {MessageType}", tags.Count, TypeNameFormatter.ForLog(messageType));
    }
    if (tags.Count == 0) {
      return;
    }

    // One pass over a tagged message is timed once, whether it ends or a hook ends it (#3500). A message with no tags
    // returned above and records nothing.
    var startedAt = Stopwatch.GetTimestamp();
    try {
      // If using scope factory, create a scope for this entire ProcessTagsAsync call
      // All hooks resolved during this call will share the same scope
      if (_scopeFactory is not null) {
        if (Logger.IsEnabled(LogLevel.Debug)) {
          Logger.LogDebug("[TAG PROCESSOR] Using scope factory to create scope");
        }
        await using var serviceScope = _scopeFactory.CreateAsyncScope();
        object? scopedResolver(Type type) => serviceScope.ServiceProvider.GetService(type);
        var tagCtx = new TagProcessingContext(message, messageType, stage, scope, changes ?? MessageChanges.For(message, messageType));
        await _processAllTagsAsync(tagCtx, scopedResolver, ct);
      } else {
        if (Logger.IsEnabled(LogLevel.Debug)) {
          Logger.LogDebug("[TAG PROCESSOR] Using direct hook resolver");
        }
        var tagCtx = new TagProcessingContext(message, messageType, stage, scope, changes ?? MessageChanges.For(message, messageType));
        await _processAllTagsAsync(tagCtx, _hookResolver!, ct);
      }
    } finally {
      _metrics?.TagProcessingDuration.Record(Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds,
        new KeyValuePair<string, object?>(METRIC_STAGE, stage.ToString()),
        new KeyValuePair<string, object?>("message_type", TypeNameFormatter.ForLog(messageType)));
    }
#pragma warning restore CA1848
  }

  /// <summary>
  /// Processes all tags for a message using the provided hook resolver.
  /// </summary>
  private async ValueTask _processAllTagsAsync(
      TagProcessingContext ctx,
      Func<Type, object?> hookResolver,
      CancellationToken ct) {
    // Get tag registrations for this message type from the registry
    foreach (var registration in MessageTagRegistry.GetTagsFor(ctx.MessageType)) {
      // Build payload using the pre-compiled builder
      var payload = registration.PayloadBuilder(ctx.Message);

      // Enforce payload size thresholds before any hook fires. Oversized payloads
      // indicate a tag author forgot to narrow Properties — error threshold aborts
      // dispatch; warning threshold just logs.
      if (!_enforcePayloadSize(payload, registration, ctx.MessageType)) {
        continue;
      }

      // Get the attribute instance
      var attribute = registration.AttributeFactory();

      // Create context and invoke hooks for this attribute type (pass stage so hooks can filter)
      await _processTagRegistrationAsync(ctx, attribute, payload, hookResolver, ct);
    }
  }

  /// <summary>
  /// Returns <c>true</c> when the payload is within configured size thresholds.
  /// Logs a warning when over the warning threshold and throws when over the
  /// error threshold.
  /// </summary>
  private bool _enforcePayloadSize(
      JsonElement payload,
      MessageTagRegistration registration,
      Type messageType) {
    // The tag's own thresholds first, then the global ones: a tag whose payloads are wide by
    // design raises its own line without loosening the check for every other tag.
    var warningThreshold = _options.ResolvePayloadSizeWarningThreshold(registration.Tag);
    var errorThreshold = _options.ResolvePayloadSizeErrorThreshold(registration.Tag);
    if (warningThreshold is null && errorThreshold is null) {
      return true;
    }

    var size = PayloadByteLength(payload);

    if (errorThreshold is int err && size > err) {
      throw new InvalidOperationException(
        $"Tag payload for message {TypeNameFormatter.ForLog(messageType)} (tag '{registration.Tag}') is {size} bytes, " +
        $"exceeding the configured error threshold of {err} bytes. " +
        $"Narrow the '{nameof(Attributes.MessageTagAttribute.Properties)}' list on the tag attribute.");
    }

    if (warningThreshold is int warn && size > warn) {
#pragma warning disable CA1848 // Diagnostic logging — performance not critical
      Logger.LogWarning(
        "[TAG PROCESSOR] Payload for {MessageType} (tag '{Tag}') is {Size} bytes, exceeding warning threshold of {Threshold} bytes.",
        TypeNameFormatter.ForLog(messageType),
        registration.Tag,
        size,
        warn);
#pragma warning restore CA1848
    }

    return true;
  }

  /// <summary>
  /// The payload's size in UTF-8 bytes — the unit the thresholds are declared, logged and compared in.
  /// </summary>
  /// <remarks>
  /// Read from the element's own UTF-8 buffer, so measuring allocates nothing. The guard this serves
  /// exists to catch an oversized payload, and it must not cost in proportion to the thing it guards
  /// against: materializing the payload as a string to read its length allocated the whole payload
  /// again on every check, per tag, and counted UTF-16 characters rather than bytes.
  /// </remarks>
  /// <docs>fundamentals/messages/message-tags#payload-size-thresholds</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Tags/MessageTagProcessorTests.cs:PayloadByteLength_CountsUtf8Bytes_NotCharactersAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Tags/MessageTagProcessorTests.cs:PayloadByteLength_DoesNotAllocateInProportionToThePayloadAsync</tests>
  internal static int PayloadByteLength(JsonElement payload) =>
    System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(payload).Length;

  /// <summary>
  /// Processes a single tag registration by creating context and invoking matching hooks.
  /// </summary>
  private async ValueTask _processTagRegistrationAsync(
      TagProcessingContext ctx,
      MessageTagAttribute attribute,
      JsonElement payload,
      Func<Type, object?> hookResolver,
      CancellationToken ct) {
    var attributeType = attribute.GetType();
    var hooks = _options.GetHooksFor(attributeType, ctx.Stage).ToList();
#pragma warning disable CA1848 // Diagnostic logging - performance not critical
    if (Logger.IsEnabled(LogLevel.Debug)) {
      Logger.LogDebug("[TAG PROCESSOR] Processing attribute {AttributeType} at stage {Stage}, found {HookCount} hooks", TypeNameFormatter.ForLog(attributeType), ctx.Stage, hooks.Count);
    }

    var currentPayload = payload;

    foreach (var registration in hooks) {
      var hookInstance = _resolveHookInstance(registration, hookResolver);
      if (hookInstance is null) {
        continue;
      }

      var hookContext = _createContextForRegistration(registration, attribute, ctx.Message, ctx.MessageType, currentPayload, ctx.Scope, ctx.Stage);
      if (hookContext is ITagContextChanges withChanges) {
        withChanges.AssignChanges(ctx.Changes);
      }
      currentPayload = await _invokeAndUpdatePayloadAsync(hookInstance, hookContext, registration, ctx.Stage, currentPayload, ct);
    }
#pragma warning restore CA1848
  }

  private object? _resolveHookInstance(TagHookRegistration registration, Func<Type, object?> hookResolver) {
#pragma warning disable CA1848
    if (Logger.IsEnabled(LogLevel.Debug)) {
      Logger.LogDebug("[TAG PROCESSOR] Resolving hook {HookType}", TypeNameFormatter.ForLog(registration.HookType));
    }
    var hookInstance = hookResolver(registration.HookType);
    if (hookInstance is null) {
      if (Logger.IsEnabled(LogLevel.Debug)) {
        Logger.LogDebug("[TAG PROCESSOR] Hook {HookType} resolved to NULL - skipping", TypeNameFormatter.ForLog(registration.HookType));
      }
      return null;
    }
    if (Logger.IsEnabled(LogLevel.Debug)) {
      Logger.LogDebug("[TAG PROCESSOR] Hook {HookType} resolved successfully", TypeNameFormatter.ForLog(registration.HookType));
    }
#pragma warning restore CA1848
    return hookInstance;
  }

  private static object _createContextForRegistration(
      TagHookRegistration registration,
      MessageTagAttribute attribute,
      object message,
      Type messageType,
      JsonElement currentPayload,
      IScopeContext? scope,
      LifecycleStage stage) {
    // For universal hooks (AttributeType == MessageTagAttribute), we need TagContext<MessageTagAttribute>
    // For typed hooks, we use the actual attribute type for the context
    var contextAttributeType = registration.AttributeType == typeof(MessageTagAttribute) ? typeof(MessageTagAttribute) : attribute.GetType();
    return contextAttributeType == typeof(MessageTagAttribute)
      ? new TagContext<MessageTagAttribute> {
        Attribute = attribute,
        Message = message,
        MessageType = messageType,
        Payload = currentPayload,
        Scope = scope,
        Stage = stage
      }
      : _createHookContextForAttribute(attribute, message, messageType, currentPayload, scope, stage);
  }

  private async ValueTask<JsonElement> _invokeAndUpdatePayloadAsync(
      object hookInstance,
      object hookContext,
      TagHookRegistration registration,
      LifecycleStage stage,
      JsonElement currentPayload,
      CancellationToken ct) {
#pragma warning disable CA1848
    if (Logger.IsEnabled(LogLevel.Debug)) {
      Logger.LogDebug("[TAG PROCESSOR] Created hook context of type {ContextType}", TypeNameFormatter.ForLog(hookContext.GetType()));
      Logger.LogDebug("[TAG PROCESSOR] Invoking hook...");
    }
    var result = await _invokeMeasuredAsync(hookInstance, hookContext, registration, stage, ct);
    if (Logger.IsEnabled(LogLevel.Debug)) {
      Logger.LogDebug("[TAG PROCESSOR] Hook invocation complete, result: {Result}", result.HasValue ? "modified payload" : "null");
    }
#pragma warning restore CA1848
    return result ?? currentPayload;
  }

  private static object _createHookContextForAttribute(
      MessageTagAttribute attribute,
      object message,
      Type messageType,
      JsonElement payload,
      IScopeContext? scope,
      LifecycleStage stage) {
    // Create the appropriate typed context based on attribute type
    if (attribute is SignalTagAttribute notificationAttr) {
      return new TagContext<SignalTagAttribute> {
        Attribute = notificationAttr,
        Message = message,
        MessageType = messageType,
        Payload = payload,
        Scope = scope,
        Stage = stage
      };
    }

    if (attribute is TelemetryTagAttribute telemetryAttr) {
      return new TagContext<TelemetryTagAttribute> {
        Attribute = telemetryAttr,
        Message = message,
        MessageType = messageType,
        Payload = payload,
        Scope = scope,
        Stage = stage
      };
    }

    if (attribute is MetricTagAttribute metricAttr) {
      return new TagContext<MetricTagAttribute> {
        Attribute = metricAttr,
        Message = message,
        MessageType = messageType,
        Payload = payload,
        Scope = scope,
        Stage = stage
      };
    }

    // Try dispatcher registry for custom attribute types
    var customContext = MessageTagHookDispatcherRegistry.TryCreateContext(
        attribute.GetType(), attribute, message, messageType, payload, scope, stage);
    if (customContext is not null) {
      return customContext;
    }

    // Fallback to base MessageTagAttribute context
    return new TagContext<MessageTagAttribute> {
      Attribute = attribute,
      Message = message,
      MessageType = messageType,
      Payload = payload,
      Scope = scope,
      Stage = stage
    };
  }

  /// <summary>
  /// Processes a tagged message by invoking all matching hooks in priority order.
  /// </summary>
  /// <typeparam name="TAttribute">The tag attribute type.</typeparam>
  /// <param name="context">The tag context with message and attribute information.</param>
  /// <param name="ct">Cancellation token.</param>
  /// <returns>A task representing the asynchronous operation.</returns>
  public async ValueTask ProcessAsync<TAttribute>(
      TagContext<TAttribute> context,
      CancellationToken ct)
      where TAttribute : MessageTagAttribute {
    if (_hookResolver is null) {
      return;
    }

    var hooks = _options.GetHooksFor<TAttribute>();
    var currentPayload = context.Payload;

    foreach (var registration in hooks) {
      var hookInstance = _hookResolver(registration.HookType);
      if (hookInstance is null) {
        continue;
      }

      // Create context with current payload
      var hookContext = _createHookContext(context, currentPayload, registration.AttributeType);
      ((ITagContextChanges)hookContext).AssignChanges(context.Changes);
      var result = await _invokeMeasuredAsync(hookInstance, hookContext, registration, context.Stage, ct);

      // Update payload if hook returned a modified one
      if (result.HasValue) {
        currentPayload = result.Value;
      }
    }
  }

  private static object _createHookContext<TAttribute>(
      TagContext<TAttribute> originalContext,
      JsonElement currentPayload,
      Type attributeType)
      where TAttribute : MessageTagAttribute {
    // If hook is for MessageTagAttribute (universal), create that context type
    if (attributeType == typeof(MessageTagAttribute)) {
      return new TagContext<MessageTagAttribute> {
        Attribute = originalContext.Attribute,
        Message = originalContext.Message,
        MessageType = originalContext.MessageType,
        Payload = currentPayload,
        Scope = originalContext.Scope,
        Stage = originalContext.Stage
      };
    }

    // Otherwise create context for the specific attribute type
    return new TagContext<TAttribute> {
      Attribute = originalContext.Attribute,
      Message = originalContext.Message,
      MessageType = originalContext.MessageType,
      Payload = currentPayload,
      Scope = originalContext.Scope,
      Stage = originalContext.Stage
    };
  }

  /// <summary>
  /// Invokes one hook, counting the invocation, timing it whether it returns or throws, and counting a throw as an
  /// error before it reaches the caller (#3500). Tagged by the hook's type and the stage it ran at. With no metrics
  /// registered the hook is invoked directly.
  /// </summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Tags/MessageTagProcessorMetricsTests.cs:HookThatRuns_IsCountedAndTimed_TaggedByHookTypeAndStageAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Tags/MessageTagProcessorMetricsTests.cs:HookThatThrows_IsCountedAsAnError_TimedAndRethrownAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Tags/MessageTagProcessorMetricsTests.cs:NoMetrics_TheHookStillRunsAsync</tests>
  private ValueTask<JsonElement?> _invokeMeasuredAsync(
      object hookInstance,
      object context,
      TagHookRegistration registration,
      LifecycleStage stage,
      CancellationToken ct) =>
    _metrics is { } metrics
      ? _invokeAndMeasureAsync(metrics, hookInstance, context, registration, stage, ct)
      : _invokeHookAsync(hookInstance, context, registration.AttributeType, ct);

  private async ValueTask<JsonElement?> _invokeAndMeasureAsync(
      LifecycleMetrics metrics,
      object hookInstance,
      object context,
      TagHookRegistration registration,
      LifecycleStage stage,
      CancellationToken ct) {
    var hookTag = new KeyValuePair<string, object?>("hook_type", TypeNameFormatter.ForLog(registration.HookType));
    var stageTag = new KeyValuePair<string, object?>(METRIC_STAGE, stage.ToString());
    metrics.TagHookInvocations.Add(1, hookTag, stageTag);
    var startedAt = Stopwatch.GetTimestamp();
    try {
      return await _invokeHookAsync(hookInstance, context, registration.AttributeType, ct);
    } catch (Exception ex) {
      metrics.TagHookErrors.Add(1, hookTag, stageTag,
        new KeyValuePair<string, object?>("error_type", TypeNameFormatter.ForLog(ex.GetType())));
      throw;
    } finally {
      metrics.TagHookDuration.Record(Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds, hookTag, stageTag);
    }
  }

  private async ValueTask<JsonElement?> _invokeHookAsync(
      object hookInstance,
      object context,
      Type attributeType,
      CancellationToken ct) {
    // Try known built-in attribute types first
    var (matched, result) = await _tryInvokeBuiltInHookAsync(hookInstance, context, attributeType, ct);
    if (matched) {
      return result;
    }

    // Try dispatcher registry for custom attribute types
#pragma warning disable CA1848 // Diagnostic logging - performance not critical
    if (Logger.IsEnabled(LogLevel.Debug)) {
      Logger.LogDebug("[TAG PROCESSOR] Trying dispatcher registry for {AttributeType}", TypeNameFormatter.ForLog(attributeType));
    }
    var dispatchResult = await MessageTagHookDispatcherRegistry.TryDispatchAsync(
        hookInstance, context, attributeType, ct);
    if (Logger.IsEnabled(LogLevel.Debug)) {
      Logger.LogDebug("[TAG PROCESSOR] Dispatcher registry result: {Result}", dispatchResult.HasValue ? "success" : "null");
    }
#pragma warning restore CA1848
    return dispatchResult;
  }

  private static async ValueTask<(bool Matched, JsonElement? Result)> _tryInvokeBuiltInHookAsync(
      object hookInstance,
      object context,
      Type attributeType,
      CancellationToken ct) {
    if (attributeType == typeof(MessageTagAttribute) &&
        hookInstance is IMessageTagHook<MessageTagAttribute> universalHook &&
        context is TagContext<MessageTagAttribute> universalContext) {
      return (true, await universalHook.OnTaggedMessageAsync(universalContext, ct));
    }

    if (attributeType == typeof(SignalTagAttribute) &&
        hookInstance is IMessageTagHook<SignalTagAttribute> notificationHook &&
        context is TagContext<SignalTagAttribute> notificationContext) {
      return (true, await notificationHook.OnTaggedMessageAsync(notificationContext, ct));
    }

    if (attributeType == typeof(TelemetryTagAttribute) &&
        hookInstance is IMessageTagHook<TelemetryTagAttribute> telemetryHook &&
        context is TagContext<TelemetryTagAttribute> telemetryContext) {
      return (true, await telemetryHook.OnTaggedMessageAsync(telemetryContext, ct));
    }

    if (attributeType == typeof(MetricTagAttribute) &&
        hookInstance is IMessageTagHook<MetricTagAttribute> metricHook &&
        context is TagContext<MetricTagAttribute> metricContext) {
      return (true, await metricHook.OnTaggedMessageAsync(metricContext, ct));
    }

    return (false, null);
  }
}
