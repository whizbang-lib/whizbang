// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using System.Linq;

namespace Whizbang.Core.Routing;

/// <summary>
/// Per-namespace command inboxes — THE DEFAULT inbox topology. The service subscribes to one
/// <c>inbox.&lt;contract-namespace&gt;</c> topic for every DISTINCT contract namespace it handles
/// commands from (derived from the receptor registry's handled-message enumeration), PLUS the
/// system broadcast inbox (<c>inbox.whizbang</c>). While the shared inbox is NOT retired
/// (mid-migration) it also carries the legacy shared-inbox subscription unchanged, making the set
/// a strict superset of the shared strategy.
/// </summary>
/// <remarks>
/// <para>The three subscription parts:</para>
/// <list type="bullet">
///   <item><b>Per-namespace command inboxes</b> — permanent; the target topology. One send, one
///   delivery, one settle: three broker operations per command instead of a fan-out across every
///   service subscribed to a catch-all.</item>
///   <item><b>System broadcast inbox</b> (<c>inbox.whizbang</c>) — permanent; carries the
///   system-command + integrity control-plane + minted-composite patterns. Broadcast/control/minted
///   envelope types NEVER route to per-namespace inboxes — the whole <c>whizbang.core</c> contract
///   subtree is reserved for it.</item>
///   <item><b>Transitional shared-inbox subscription</b> — present only while
///   <see cref="RoutingOptions.SharedInboxRetired"/> is false, i.e. mid-migration
///   (<see cref="RoutingOptions.KeepSharedInbox"/>, a partial flip, or an explicitly selected
///   legacy strategy). It keeps every command flowing exactly as the pre-migration topology did,
///   so a service can receive from upgraded and un-upgraded publishers at once.</item>
/// </list>
/// <para>Selected by default (<see cref="RoutingOptions"/>'s constructor); name a non-standard
/// transitional topic with <see cref="InboxRoutingOptionsBuilder.UseNamespaceInboxes"/>.</para>
/// </remarks>
/// <docs>fundamentals/dispatcher/routing#namespace-inbox</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/NamespaceInboxStrategyTests.cs</tests>
/// <remarks>
/// Creates the strategy bound to its service's <see cref="RoutingOptions"/> (topology arc
/// phase 7): <see cref="RoutingOptions.SharedInboxRetired"/> is consulted LIVE on every
/// subscription computation — a configuration-bound retirement (applied on options
/// resolution) needs no strategy re-registration, mirroring the outbox flip set.
/// </remarks>
/// <param name="routingOptions">The service's routing options; null behaves like the
/// unbound overload (retirement can never engage).</param>
/// <param name="sharedInboxTopic">Today's shared inbox topic. Default: "inbox".</param>
/// <param name="controlClass">The control-class options (topology arc phase 9); null keeps the
/// pre-phase-9 single-broadcast-entity shape. Consulted LIVE, like the retirement flag.</param>
public sealed class NamespaceInboxStrategy(
    RoutingOptions? routingOptions,
    string sharedInboxTopic = Whizbang.Contracts.TransportNames.SHARED_INBOX_TOPIC,
    ControlClassOptions? controlClass = null) : IInboxRoutingStrategy {
  /// <summary>Backing constant for <see cref="OwnedCommandInboxMetadataKey"/>.</summary>
  private const string OWNED_COMMAND_INBOX_METADATA_KEY = "OwnedCommandInbox";

  /// <summary>
  /// Metadata key marking a subscription as an OWNED per-namespace command inbox. Provisioners
  /// key the startup ownership-drift check on this marker (a second service's subscription on
  /// an owned command inbox is a modeling error — one service per command namespace).
  /// </summary>
  public static string OwnedCommandInboxMetadataKey => OWNED_COMMAND_INBOX_METADATA_KEY;

  /// <summary>Backing constant for <see cref="ServiceControlInboxMetadataKey"/>.</summary>
  private const string SERVICE_CONTROL_INBOX_METADATA_KEY = "ServiceControlInbox";

  /// <summary>Backing constant for the routing-pattern metadata key the transports read.</summary>
  private const string ROUTING_PATTERNS_METADATA_KEY = "RoutingPatterns";

  /// <summary>
  /// Metadata key marking a subscription as this service's OWN control inbox (#2090,
  /// <see cref="CommandInboxNaming.ServiceControlTopicFor"/>): the address directed integrity traffic to this service
  /// is sent to, which <c>RepairTopicResolver</c> advertises.
  /// </summary>
  public static string ServiceControlInboxMetadataKey => SERVICE_CONTROL_INBOX_METADATA_KEY;

  /// <summary>True when <paramref name="metadata"/> carries the service-control-inbox marker set to true.</summary>
  /// <param name="metadata">A subscription's metadata.</param>
  /// <returns>True for this service's own control inbox.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/NamespaceInboxStrategyTests.cs:IsServiceControlInbox_NoMetadataOrNoMarker_IsFalseAsync</tests>
  public static bool IsServiceControlInbox(IReadOnlyDictionary<string, object>? metadata) {
    if (metadata is null || !metadata.TryGetValue(SERVICE_CONTROL_INBOX_METADATA_KEY, out var marker)) {
      return false;
    }
    // Only the boolean true marks the control inbox; any other value, of any type, does not.
    return true.Equals(marker);
  }

  /// <summary>Gets the system broadcast inbox topic (<c>inbox.whizbang</c>). Naming shared
  /// with the publish side through <see cref="CommandInboxNaming"/> (phase 6).</summary>
  public static string SystemBroadcastInboxTopic => CommandInboxNaming.SystemBroadcastTopic;

  /// <summary>Backing constant for <see cref="ControlClassMetadataKey"/>.</summary>
  private const string CONTROL_CLASS_METADATA_KEY = "ControlClassSubscription";

  /// <summary>
  /// Metadata key marking a subscription as belonging to the CONTROL CLASS (topology arc
  /// phase 9). Provisioners read it to create the entity WITHOUT sessions: control consumers need
  /// no ordering, so the accept/lock machinery is pure idle cost for this class — and a sessionless
  /// entity is one whose delivery counter actually rises under lock loss, which restores the
  /// broker's own dead-letter valve for it (phase 8.5 established that a session-enabled entity's
  /// never does).
  /// </summary>
  public static string ControlClassMetadataKey => CONTROL_CLASS_METADATA_KEY;

  private readonly SharedTopicInboxStrategy _transitionalShared = new(sharedInboxTopic);
  private readonly RoutingOptions? _routingOptions = routingOptions;
  private readonly ControlClassOptions? _controlClass = controlClass;

  /// <summary>
  /// True when <paramref name="subscription"/> carries the control-class marker — the single
  /// question both provisioners ask before choosing session enablement.
  /// </summary>
  /// <param name="subscription">The subscription to test.</param>
  /// <returns>True for control-class subscriptions.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/ControlClassSubscriptionSplitTests.cs:ControlSplitOn_AddsADedicatedControlEntityAsync</tests>
  public static bool IsControlClassSubscription(InboxSubscription? subscription) =>
    subscription?.Metadata?.TryGetValue(CONTROL_CLASS_METADATA_KEY, out var marker) == true
      && marker is true;

  /// <summary>
  /// Creates the strategy. The transitional shared-inbox subscription (superset guarantee,
  /// retires with <see cref="RoutingOptions.RetireSharedInbox"/>) uses
  /// <paramref name="sharedInboxTopic"/>. Without bound options the strategy can never see a
  /// retirement flag — prefer the options-bound overload (what
  /// <see cref="InboxRoutingOptionsBuilder.UseNamespaceInboxes"/> wires).
  /// </summary>
  /// <param name="sharedInboxTopic">Today's shared inbox topic. Default: "inbox".</param>
  public NamespaceInboxStrategy(string sharedInboxTopic = Whizbang.Contracts.TransportNames.SHARED_INBOX_TOPIC)
      : this(null, sharedInboxTopic) { }

  /// <summary>
  /// Legacy singular surface — returns today's shared-inbox subscription (the transitional
  /// part), because a single subscription cannot express the per-namespace set. Consumers of
  /// this strategy must use the plural <see cref="GetSubscriptions"/> seam. Under
  /// shared-inbox retirement (phase 7) this surface THROWS: the only subscription it can
  /// express is the retired one, and answering with it would silently recreate the catch-all.
  /// </summary>
  /// <inheritdoc />
  /// <exception cref="InvalidOperationException">Thrown when
  /// <see cref="RoutingOptions.SharedInboxRetired"/> is set on the bound options.</exception>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/NamespaceInboxStrategyTests.cs:GetSubscription_Singular_UnderRetirement_ThrowsAsync</tests>
  public InboxSubscription GetSubscription(
    IReadOnlySet<string> ownedDomains,
    string serviceName,
    MessageKind kind
  ) {
    if (_routingOptions?.SharedInboxRetired == true) {
      throw new InvalidOperationException(
        "The shared inbox is retired (RetireSharedInbox): the singular GetSubscription surface "
        + "can only express the retired shared-inbox subscription, and answering with it would "
        + "recreate the catch-all. Consume the plural GetSubscriptions seam instead.");
    }
    return _transitionalShared.GetSubscription(ownedDomains, serviceName, kind);
  }

  /// <summary>
  /// The full subscription set: per-namespace command inboxes (from the handled-message
  /// enumeration), the system broadcast inbox, and — until
  /// <see cref="RoutingOptions.SharedInboxRetired"/> — the transitional shared-inbox
  /// subscription. Under retirement the set is exactly per-namespace inboxes + the broadcast
  /// inbox: no catch-all remnant.
  /// </summary>
  /// <param name="context">Service identity, owned domains, handled-message enumeration, and
  /// consumed event namespaces.</param>
  /// <returns>The subscription set; never empty (the system broadcast part is unconditional).</returns>
  /// <exception cref="ArgumentNullException">Thrown when context is null.</exception>
  /// <exception cref="InvalidOperationException">Thrown when retirement is enabled while the
  /// command-namespace flip is incomplete (the retirement guard).</exception>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/NamespaceInboxStrategyTests.cs:GetSubscriptions_UnderRetirement_ExactlyPerNamespaceInboxesPlusBroadcastAsync</tests>
  /// <docs>fundamentals/dispatcher/routing#namespace-inbox</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/NamespaceInboxStrategyTests.cs:GetSubscriptions_HandledCommandNamespaces_OnePerDistinctNamespaceAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/NamespaceInboxStrategyTests.cs:GetSubscriptions_ContainsTodaysSharedSubscriptionUnchangedAsync</tests>
  public IReadOnlyList<InboxSubscription> GetSubscriptions(InboxSubscriptionContext context) {
    ArgumentNullException.ThrowIfNull(context);

    // Retirement guard (phase 7), defense in depth for manually constructed options — the
    // WithRouting options factory enforces the same invariant at startup: dropping the shared
    // subscription while any namespace still publishes to the shared inbox is silent loss.
    _routingOptions?.ThrowIfRetirementIncomplete();

    var subscriptions = new List<InboxSubscription>();

    // Part 1 (permanent): one inbox per DISTINCT handled COMMAND contract namespace, filtered to the command TYPES
    // this service handles (#2089). The entity is not exclusive: every service handling a command of the namespace
    // subscribes to it, so a namespace-wide (1=1) filter handed each of them all of its traffic. Sorted for
    // deterministic manifests; framework-reserved namespaces ride part 2 instead.
    var commandPatterns = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
    foreach (var handled in context.HandledMessages) {
      if (handled.Kind != MessageKind.Command || string.IsNullOrWhiteSpace(handled.ContractNamespace)) {
        continue;
      }
      var contractNamespace = Whizbang.Contracts.TransportNames.TopicEntity(handled.ContractNamespace);
      if (CommandInboxNaming.IsFrameworkReserved(contractNamespace)) {
        continue;
      }
      if (!commandPatterns.TryGetValue(contractNamespace, out var patterns)) {
        commandPatterns[contractNamespace] = patterns = new SortedSet<string>(StringComparer.Ordinal);
      }
      patterns.UnionWith(CommandSubjectPatterns(handled.MessageTypeName, contractNamespace));
    }

    foreach (var (contractNamespace, patterns) in commandPatterns) {
      List<string> routingPatterns = [.. patterns];
      subscriptions.Add(new InboxSubscription(
        Topic: CommandInboxNaming.TopicFor(contractNamespace),
        FilterExpression: string.Join(",", routingPatterns),
        Metadata: new Dictionary<string, object> {
          [OWNED_COMMAND_INBOX_METADATA_KEY] = true,
          ["ContractNamespace"] = contractNamespace,
          [ROUTING_PATTERNS_METADATA_KEY] = routingPatterns
        }));
    }

    // Part 1b (permanent, #2090): this service's OWN control inbox. Directed integrity traffic is addressed here and
    // nowhere else: only this service subscribes to the entity, so the topic IS the filter.
    subscriptions.Add(new InboxSubscription(
      Topic: CommandInboxNaming.ServiceControlTopicFor(context.ServiceName),
      FilterExpression: null,
      Metadata: new Dictionary<string, object> {
        [SERVICE_CONTROL_INBOX_METADATA_KEY] = true
      }));

    // Part 2 (permanent) — the system broadcast inbox. Patterns come from the SAME builder the
    // shared strategy uses today (with no owned domains), so it carries exactly the
    // system-command + control-plane + minting patterns — locked by tests.
    var systemPatterns = SharedTopicInboxStrategy.BuildRoutingPatterns(FrozenSet<string>.Empty);

    // Part 2b (topology arc phase 9, opt-in) — THE DURABLE/SUPERSEDABLE SPLIT. Session enablement
    // is a property of the ENTITY, so a single broadcast entity cannot be both session-ordered for
    // durable system commands and sessionless for control. Under the split the supersedable family
    // (whizbang.core.messaging.*) MOVES to its own entity; durable system commands and composite
    // envelopes — whose payload is real, not supersedable — stay put. The two pattern sets
    // partition the original: nothing is dropped and nothing is carried twice.
    if ((_controlClass ?? _routingOptions?.ControlClass)?.SessionlessSubscriptions == true) {
      var controlPatterns = new List<string>();
      var durablePatterns = new List<string>();
      foreach (var pattern in systemPatterns) {
        (SharedTopicInboxStrategy.IsControlPlanePattern(pattern) ? controlPatterns : durablePatterns)
          .Add(pattern);
      }

      systemPatterns = durablePatterns;
      subscriptions.Add(new InboxSubscription(
        Topic: CommandInboxNaming.ControlBroadcastTopic,
        FilterExpression: string.Join(",", controlPatterns),
        Metadata: new Dictionary<string, object> {
          [ROUTING_PATTERNS_METADATA_KEY] = controlPatterns,
          [CONTROL_CLASS_METADATA_KEY] = true
        }));
    }

    subscriptions.Add(new InboxSubscription(
      Topic: CommandInboxNaming.SystemBroadcastTopic,
      FilterExpression: string.Join(",", systemPatterns),
      Metadata: new Dictionary<string, object> {
        [ROUTING_PATTERNS_METADATA_KEY] = systemPatterns
      }));

    // Part 3 (transitional) — today's shared-inbox subscription UNCHANGED, so the set is a
    // strict superset of the shared strategy while publishers still target it. Under
    // RETIREMENT (phase 7, the migration end-state) this part is DROPPED: the subscription
    // set becomes exactly per-namespace inboxes + the system broadcast inbox — no catch-all
    // remnant. Rollback = clear RetireSharedInbox; the transitional subscription returns.
    if (_routingOptions?.SharedInboxRetired != true) {
      subscriptions.Add(_transitionalShared.GetSubscription(
        context.OwnedDomains, context.ServiceName, MessageKind.Command));
    }

    return subscriptions;
  }

  /// <summary>
  /// The wire subjects a handled command can arrive with (#2089): <c>{namespace}.{typename}</c>, lowercase, as the
  /// publisher stamps it. A nested type has two spellings (the outbox's CLR simple name <c>Outer+Inner</c> and a direct
  /// send's <c>Inner</c>), so both match; a type name outside its contract namespace matches by its simple name.
  /// </summary>
  /// <param name="messageTypeName">The handled type's dotted full name.</param>
  /// <param name="contractNamespace">Its lowercase contract namespace.</param>
  /// <returns>One or two exact routing patterns.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/NamespaceInboxStrategyTests.cs:GetSubscriptions_NestedCommandType_MatchesBothWireSpellingsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/NamespaceInboxStrategyTests.cs:GetSubscriptions_TypeNameOutsideItsNamespace_UsesTheSimpleNameAsync</tests>
  internal static IEnumerable<string> CommandSubjectPatterns(string messageTypeName, string contractNamespace) {
    // not a transport name: the routing key (the subject a subscription filters on), which the shared naming does not cover yet (#3539)
    var lowered = messageTypeName.ToLowerInvariant();
    var prefix = contractNamespace + ".";
    var lastDot = lowered.LastIndexOf('.');
    var simple = lowered[(lastDot + 1)..];
    if (!lowered.StartsWith(prefix, StringComparison.Ordinal)) {
      return [prefix + simple];
    }
    var relative = lowered[prefix.Length..];
    return relative.Contains('.', StringComparison.Ordinal)
      ? [prefix + relative.Replace('.', '+'), prefix + simple]
      : [prefix + relative];
  }

  /// <summary>
  /// Computes every contract namespace this service consumes ANY constituent from — the union
  /// of receptor-handled message namespaces (all kinds) and the perspective/receptor/manual
  /// consumed event namespaces. This is the composite/raw-carry routing surface (the spec's
  /// flagged highest-risk mapping): a composite must route to every service that handles any
  /// constituent's namespace, and receptor-only enumeration misses perspective-consumed events.
  /// Note the minted composite ENVELOPE types themselves ride the system/minting patterns on
  /// the broadcast inbox — they never route to per-namespace inboxes.
  /// </summary>
  /// <param name="context">The subscription context.</param>
  /// <returns>Lowercase-invariant namespace set; empty when the service consumes nothing.</returns>
  /// <exception cref="ArgumentNullException">Thrown when context is null.</exception>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/NamespaceInboxStrategyTests.cs:ComputeConsumedNamespaces_UnionsHandledAndConsumedEventNamespacesAsync</tests>
  public static IReadOnlySet<string> ComputeConsumedNamespaces(InboxSubscriptionContext context) {
    ArgumentNullException.ThrowIfNull(context);

    var namespaces = new HashSet<string>(StringComparer.Ordinal);
    namespaces.UnionWith(context.HandledMessages
      .Select(handled => handled.ContractNamespace)
      .Where(contractNamespace => !string.IsNullOrWhiteSpace(contractNamespace))
      .Select(Whizbang.Contracts.TransportNames.TopicEntity));
    namespaces.UnionWith(context.ConsumedEventNamespaces
      .Where(consumed => !string.IsNullOrWhiteSpace(consumed))
      .Select(Whizbang.Contracts.TransportNames.TopicEntity));
    return namespaces;
  }

}
