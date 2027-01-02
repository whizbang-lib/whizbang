// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq;
using Azure;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Addressing;

namespace Whizbang.Transports.AzureServiceBus;

/// <summary>
/// The ONE code path for creating Azure Service Bus entities (topology arc phase 5): both the
/// transport's subscribe-time auto-provision and the provisioner's manifest-driven DARK
/// provisioning delegate here, so session/lock/delivery settings and filter-rule shapes can
/// never drift between the two.
/// </summary>
/// <docs>fundamentals/dispatcher/routing#topology-manifest</docs>
/// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/ServiceBusInfrastructureProvisionerManifestTests.cs:ProvisionManifest_CreatesSubscriptionsWithTransportSettingsAsync</tests>
/// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusProvisioningPathTests.cs:SubscribeAsync_TopicAndSubscriptionMissing_CreatesBothAsync</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1848:Use the LoggerMessage delegates", Justification = "Infrastructure provisioning - startup overhead not critical")]
internal static partial class ServiceBusEntityProvisioning {
  /// <summary>The rule name both provisioning paths converge on (the first of the split rules, #2089).</summary>
  internal const string ROUTING_PATTERN_RULE_NAME = "RoutingPatternFilter";

  /// <summary>The broker's limit on a SQL filter expression, in characters.</summary>
  internal const int MAX_SQL_FILTER_LENGTH = 1024;

  /// <summary>Joins the LIKE clauses of one rule.</summary>
  private const string OR_SEPARATOR = " OR ";

  /// <summary>
  /// Ensures a topic exists — check-then-create with 409 race tolerance (another instance
  /// creating the same topic between the check and the create is expected fleet behavior).
  /// </summary>
  internal static async Task EnsureTopicExistsAsync(
      IServiceBusAdminClient adminClient,
      string topicName,
      ILogger logger,
      CancellationToken cancellationToken) {
    try {
      if (!await adminClient.TopicExistsAsync(topicName, cancellationToken)) {
        await adminClient.CreateTopicAsync(topicName, cancellationToken);
        if (logger.IsEnabled(LogLevel.Information)) {
          logger.LogInformation("Auto-created topic '{TopicName}'", topicName);
        }
      }
    } catch (RequestFailedException ex) when (ex.Status == 409) {
      // Race condition — another instance created it, safe to ignore
      if (logger.IsEnabled(LogLevel.Debug)) {
        logger.LogDebug(ex, "Topic '{TopicName}' already exists (race condition)", topicName);
      }
    }
  }

  /// <summary>
  /// Creates a subscription with the transport's settings — <c>EnableSessions</c> drives
  /// RequiresSession, <c>MaxDeliveryAttempts</c> the delivery cap, and
  /// <c>SubscriptionLockDuration</c> the lock — so a DARK-provisioned subscription is
  /// indistinguishable from a subscribe-time one.
  /// </summary>
  /// <param name="adminClient">The management-plane client.</param>
  /// <param name="options">The transport's options.</param>
  /// <param name="topicName">The topic to subscribe under.</param>
  /// <param name="subscriptionName">The subscription name.</param>
  /// <param name="logger">Logger.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <param name="controlClass">
  /// True for a CONTROL-CLASS entity (topology arc phase 9): the subscription is created WITHOUT
  /// sessions regardless of <c>EnableSessions</c>. Control consumers need no ordering, so the
  /// accept/lock machinery is pure idle cost for this class — and a sessionless entity is one whose
  /// delivery counter actually rises under lock loss, which restores the broker's own dead-letter
  /// valve (phase 8.5 established a session-enabled entity's never does). The flag can only ever
  /// REMOVE sessions: a host that disabled them globally is unaffected.
  /// </param>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AsbControlClassProvisioningTests.cs:ProvisionManifest_ControlClassSubscription_CreatedWithoutSessionsAsync</tests>
  internal static async Task CreateSubscriptionAsync(
      IServiceBusAdminClient adminClient,
      AzureServiceBusOptions options,
      string topicName,
      string subscriptionName,
      ILogger logger,
      CancellationToken cancellationToken,
      bool controlClass = false) {
    if (logger.IsEnabled(LogLevel.Information)) {
      logger.LogInformation("Creating subscription {TopicName}/{SubscriptionName}", topicName, subscriptionName);
    }
    if (options.EnableSessions && !controlClass) {
      await adminClient.CreateSubscriptionAsync(topicName, subscriptionName, requiresSession: true, options.MaxDeliveryAttempts, options.SubscriptionLockDuration, cancellationToken);
    } else {
      await adminClient.CreateSubscriptionAsync(topicName, subscriptionName, options.MaxDeliveryAttempts, options.SubscriptionLockDuration, cancellationToken);
    }
  }

  /// <summary>What a subscription's user metadata starts with when it records the subscriber the subscription belongs to.</summary>
  internal const string SUBSCRIBER_STAMP_PREFIX = "whizbang-subscriber:";

  /// <summary>
  /// Finds a second subscriber on one subscription (#3539). A subscription name is not one to one with its subscriber
  /// (<see cref="Whizbang.Contracts.TransportNames.AzureServiceBusSubscription"/> lower-cases, replaces characters and
  /// cuts at the broker's limit), so two subscribers on one topic can resolve to one subscription and each receive only
  /// part of its messages. The subscription's user metadata records the subscriber it belongs to: an unmarked
  /// subscription is marked with this subscriber, and one marked with another subscriber is reported (an error log and
  /// a drift finding, which degrades health). Names are never changed, and start-up is never blocked.
  /// </summary>
  /// <param name="adminClient">The management-plane client.</param>
  /// <param name="topicName">The topic.</param>
  /// <param name="subscriptionName">The subscription.</param>
  /// <param name="subscriberName">The subscribing service, as configured.</param>
  /// <param name="driftState">Where a finding is recorded; null records none.</param>
  /// <param name="logger">Logger.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the subscription has been checked.</returns>
  /// <docs>messaging/transports/azure-service-bus#two-subscribers-one-subscription-name</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/ServiceBusSubscriberCollisionTests.cs</tests>
  internal static async Task CheckSubscriberAsync(
      IServiceBusAdminClient adminClient,
      string topicName,
      string subscriptionName,
      string subscriberName,
      Whizbang.Core.Routing.TopologyDriftState? driftState,
      ILogger logger,
      CancellationToken cancellationToken) {
    try {
      var recorded = (await adminClient.GetSubscriptionAsync(topicName, subscriptionName, cancellationToken)).UserMetadata;
      if (string.IsNullOrEmpty(recorded)) {
        // Unmarked: created by this start, or by a release that records nothing. It keeps its name and gets its subscriber.
        await adminClient.WriteSubscriptionUserMetadataAsync(
          topicName, subscriptionName, SUBSCRIBER_STAMP_PREFIX + subscriberName, cancellationToken);
        return;
      }
      if (!recorded.StartsWith(SUBSCRIBER_STAMP_PREFIX, StringComparison.Ordinal)) {
        // Metadata someone else wrote: not ours to replace, and it names no subscriber to compare with.
        return;
      }
      var recordedSubscriber = recorded[SUBSCRIBER_STAMP_PREFIX.Length..];
      if (string.Equals(recordedSubscriber, subscriberName, StringComparison.Ordinal)) {
        return;
      }
      LogSharedSubscription(logger, topicName, subscriptionName, recordedSubscriber, subscriberName);
      driftState?.Record(new Whizbang.Core.Routing.TopologyDriftFinding(
        topicName,
        subscriptionName,
        $"two subscribers share this subscription, so each receives only part of its messages: '{recordedSubscriber}' and '{subscriberName}' give the same subscription name"));
    } catch (Exception ex) when (ex is RequestFailedException or NotSupportedException) {
      // Best effort, as the ownership drift check is: a management-plane failure, or an admin client that cannot
      // write metadata, never blocks provisioning or start-up.
      LogSubscriberCheckSkipped(logger, ex, topicName, subscriptionName);
    }
  }

  [LoggerMessage(EventId = 8, Level = LogLevel.Error,
    Message = "Subscription {TopicName}/{SubscriptionName} is shared by two subscribers, '{RecordedSubscriber}' and '{Subscriber}': their names give the same subscription name, so each receives only part of the topic's messages. Give one of them a name that differs within the first 50 characters of '<subscriber>-<topic>'")]
  private static partial void LogSharedSubscription(
    ILogger logger, string topicName, string subscriptionName, string recordedSubscriber, string subscriber);

  [LoggerMessage(EventId = 9, Level = LogLevel.Debug,
    Message = "Subscriber check on {TopicName}/{SubscriptionName} skipped (the subscription's metadata could not be read or written)")]
  private static partial void LogSubscriberCheckSkipped(ILogger logger, Exception exception, string topicName, string subscriptionName);

  /// <summary>
  /// Applies the routing-pattern SqlFilter rule, converging idempotently: when the
  /// subscription's rules already equal the desired filter, nothing is touched (deleting and
  /// recreating opens a brief no-rule window in which published messages match nothing and are
  /// silently dropped). Failures are logged and swallowed — a filterless subscription is
  /// over-delivery, not data loss.
  /// </summary>
  /// <returns>
  /// <see langword="true"/> when the rules have converged; <see langword="false"/> when a failure was logged, so a caller
  /// does not remember the subscription as provisioned (#2826).
  /// </returns>
  internal static async Task<bool> ApplyRoutingPatternFilterAsync(
      IServiceBusAdminClient adminClient,
      string topicName,
      string subscriptionName,
      IEnumerable<string> routingPatterns,
      ILogger logger,
      CancellationToken cancellationToken) {
    // Build SQL filter expression
    // "ns1.#,ns2.#" → "sys.Label LIKE 'ns1.%' OR sys.Label LIKE 'ns2.%'"
    // NOTE: Azure Service Bus SqlFilter uses sys.Label for the Subject/Label property,
    // NOT [Subject]. The [Subject] syntax doesn't work for SqlRuleFilter expressions.
    // See: https://learn.microsoft.com/en-us/azure/service-bus-messaging/service-bus-messaging-sql-filter
    var likePatterns = routingPatterns
      .Select(p => p.Replace(".#", ".%").Replace(".*", ".%").Replace("#", "%").Replace("*", "%"))
      .Select(p => $"sys.Label LIKE '{p}'");

    // #2089: a command inbox filters to each handled command type, which can be more exact subjects than one SQL filter
    // holds (1,024 characters). The clauses are split across as many rules as they need, each within the limit; the
    // broker delivers a message once when any rule matches. The first rule keeps the historical name.
    var desired = SplitIntoRules(likePatterns);

    try {
      // Idempotency: when the subscription's rules already converge on exactly the desired
      // SqlFilters, leave them alone. Deleting-then-recreating opens a brief no-rule window in
      // which published messages match nothing and are silently dropped — resubscribes (deploy,
      // connection recovery, receive-liveness watchdog) must not reopen that window for a no-op.
      var existingRules = new List<RuleProperties>();
      await foreach (var rule in adminClient.GetRulesAsync(topicName, subscriptionName, cancellationToken)) {
        existingRules.Add(rule);
      }
      if (_alreadyConverged(existingRules, desired)) {
        if (logger.IsEnabled(LogLevel.Debug)) {
          logger.LogDebug(
            "[SqlFilter] Rule already correct on {TopicName}/{SubscriptionName}; skipping re-application",
            topicName,
            subscriptionName);
        }
        return true;
      }

      // Delete existing rules (including $Default)
      var deletedRules = new List<string>();
      foreach (var ruleName in existingRules.Select(rule => rule.Name)) {
        await adminClient.DeleteRuleAsync(topicName, subscriptionName, ruleName, cancellationToken);
        deletedRules.Add(ruleName);
      }

      // Create the SqlFilter rules
      foreach (var (name, expression) in desired) {
        await adminClient.CreateRuleAsync(
          topicName, subscriptionName, new CreateRuleOptions(name, new SqlRuleFilter(expression)), cancellationToken);
      }

      if (logger.IsEnabled(LogLevel.Debug)) {
        logger.LogDebug(
          "[SqlFilter] Deleted {RuleCount} existing rules and applied {FilterCount} SqlFilter rule(s) '{SqlExpression}' to {TopicName}/{SubscriptionName}",
          deletedRules.Count,
          desired.Count,
          string.Join(OR_SEPARATOR, desired.Select(rule => rule.Expression)),
          topicName,
          subscriptionName);
      }
      return true;
    } catch (Exception ex) {
      logger.LogWarning(
        ex,
        "Failed to apply routing pattern filter to {TopicName}/{SubscriptionName}. Proceeding without filter.",
        topicName,
        subscriptionName
      );
      return false;
    }
  }

  /// <summary>
  /// Splits LIKE clauses into named rules whose expressions each stay within <see cref="MAX_SQL_FILTER_LENGTH"/>
  /// (#2089). Order is kept; a single clause longer than the limit still gets a rule of its own (the broker refuses it,
  /// which is logged, rather than a pattern silently disappearing).
  /// </summary>
  /// <param name="likeClauses">The clauses, in order.</param>
  /// <returns>The rules: <see cref="ROUTING_PATTERN_RULE_NAME"/>, then <c>-2</c>, <c>-3</c> and so on.</returns>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusProvisioningPathTests.cs:SubscribeAsync_RoutingPatternsBeyondOneFilterLimit_SplitAcrossRulesWithinTheLimitAsync</tests>
  internal static List<(string Name, string Expression)> SplitIntoRules(IEnumerable<string> likeClauses) {
    var expressions = new List<string>();
    var current = new System.Text.StringBuilder();
    foreach (var clause in likeClauses) {
      if (current.Length > 0 && current.Length + OR_SEPARATOR.Length + clause.Length > MAX_SQL_FILTER_LENGTH) {
        expressions.Add(current.ToString());
        current.Clear();
      }
      if (current.Length > 0) {
        current.Append(OR_SEPARATOR);
      }
      current.Append(clause);
    }
    if (current.Length > 0) {
      expressions.Add(current.ToString());
    }
    // not a transport name: a filter rule's name on a subscription
    return [.. expressions.Select((expression, i) => (i == 0 ? ROUTING_PATTERN_RULE_NAME : $"{ROUTING_PATTERN_RULE_NAME}-{i + 1}", expression))];
  }

  /// <summary>The rule an event subscription excludes its opted-out event types with (#2175).</summary>
  internal const string EXCLUDED_EVENT_TYPES_RULE_NAME = "ExcludedEventTypes";

  /// <summary>
  /// The SQL filter of the excluded-event-types rule (#2175):
  /// <c>sys.Label IS NULL OR NOT (sys.Label IN ('a', 'b'))</c> over the subjects, quotes doubled. The null guard keeps a
  /// message published without a subject delivered, as the match-all rule did (in SQL, <c>NULL IN (...)</c> is unknown,
  /// and a filter that is unknown drops the message).
  /// </summary>
  /// <param name="subjects">The excluded subjects, at least one.</param>
  /// <returns>The filter expression.</returns>
  internal static string BuildExcludedEventTypesExpression(IReadOnlyList<string> subjects) =>
    "sys.Label IS NULL OR NOT (sys.Label IN ("
    + string.Join(", ", subjects.Select(subject => $"'{subject.Replace("'", "''", StringComparison.Ordinal)}'"))
    + "))";

  /// <summary>
  /// Converges an event subscription on its opt-out list (#2175), idempotently. With subjects, the
  /// <see cref="EXCLUDED_EVENT_TYPES_RULE_NAME"/> rule carries the filter and the match-all <c>$Default</c> rule is
  /// removed once it does. With none, a subscription that never excluded anything is not touched at all, and one that
  /// did has its rule replaced in place by a match-all filter. Rules are only ever created or replaced in place before
  /// anything is removed, so the subscription is never without a rule that delivers.
  /// </summary>
  /// <remarks>
  /// Performance: the broker evaluates a SQL filter rule more slowly than the default match-all (<c>TrueFilter</c>)
  /// rule. Only a subscription with a non-empty list carries one, and its small broker-side throughput cost is
  /// outweighed by the delivery work saved for every excluded event; a subscription that excludes nothing keeps
  /// <c>$Default</c> untouched.
  /// </remarks>
  /// <param name="adminClient">The management-plane client.</param>
  /// <param name="topicName">The topic.</param>
  /// <param name="subscriptionName">The subscription.</param>
  /// <param name="subjects">The excluded subjects; empty to deliver every event.</param>
  /// <param name="logger">Logger.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>
  /// <see langword="true"/> when the subscription is in the state wanted (an exclusion too long to apply converges on
  /// delivering every event, #2835); <see langword="false"/> when a failure was logged, so a caller does not remember it as done (#2826).
  /// </returns>
  internal static async Task<bool> ApplyExcludedEventTypesAsync(
      IServiceBusAdminClient adminClient,
      string topicName,
      string subscriptionName,
      IReadOnlyList<string> subjects,
      ILogger logger,
      CancellationToken cancellationToken) {
    var desired = subjects.Count == 0 ? null : BuildExcludedEventTypesExpression(subjects);
    if (desired?.Length > MAX_SQL_FILTER_LENGTH) {
      // One NOT IN cannot be split across rules: the broker delivers a message when ANY rule matches, so a second rule
      // would deliver everything the first excludes. Over the limit, the subscription converges on delivering every
      // event (#2835): an exclusion rule an earlier, shorter list left must not keep excluding that list. The
      // transport consumer decides this at startup and reports it; this is the backstop for a destination it did not build.
      LogExclusionTooLong(logger, topicName, subscriptionName, subjects.Count, desired.Length, MAX_SQL_FILTER_LENGTH);
      desired = null;
    }

    try {
      var existing = new List<RuleProperties>();
      await foreach (var rule in adminClient.GetRulesAsync(topicName, subscriptionName, cancellationToken)) {
        existing.Add(rule);
      }
      var ours = existing.Find(rule => rule.Name == EXCLUDED_EVENT_TYPES_RULE_NAME);
      var matchAllDefault = existing.Find(rule => rule.Name == DEFAULT_RULE_NAME);

      if (desired is null) {
        // A subscription that never excluded anything is not touched. One that did keeps its rule, replaced in place
        // by a match-all filter: removing it could race another instance removing $Default and leave no rule at all.
        if (ours is not null && !_isMatchAll(ours.Filter)) {
          ours.Filter = new TrueRuleFilter();
          await adminClient.UpdateRuleAsync(topicName, subscriptionName, ours, cancellationToken);
        } else if (existing.Count == 0) {
          // A subscription with no rule delivers nothing: receiving everything needs the match-all rule (#2835). Only
          // when there is no rule at all, since a rule this code does not manage decides what the subscription gets.
          await _restoreMatchAllDefaultAsync(adminClient, topicName, subscriptionName, cancellationToken);
        }
        LogDeliversEveryEvent(logger, topicName, subscriptionName);
        return true;
      }

      if (ours is null) {
        await _createOrUpdateAsync(adminClient, topicName, subscriptionName, desired, cancellationToken);
      } else if (ours.Filter is not SqlRuleFilter current || current.SqlExpression != desired) {
        ours.Filter = new SqlRuleFilter(desired);
        await adminClient.UpdateRuleAsync(topicName, subscriptionName, ours, cancellationToken);
      }

      // The filter is in place, so the match-all rule can go. Another instance may have removed it already.
      if (matchAllDefault is not null) {
        await _removeMatchAllDefaultAsync(adminClient, topicName, subscriptionName, cancellationToken);
      }

      foreach (var foreign in existing.Where(rule => rule.Name is not (EXCLUDED_EVENT_TYPES_RULE_NAME or DEFAULT_RULE_NAME))) {
        LogForeignRuleRemains(logger, topicName, subscriptionName, foreign.Name);
      }
      LogExcludes(logger, topicName, subscriptionName, desired);
      return true;
    } catch (Exception ex) {
      LogExclusionFailed(logger, ex, topicName, subscriptionName);
      return false;
    }
  }

  /// <summary>The rule admitting a message addressed to the subscribing service (#2847).</summary>
  internal const string ADDRESSED_TO_SELF_RULE_NAME = "addressed-to-self";

  /// <summary>The rule admitting a message addressed to every service (#2847).</summary>
  internal const string ADDRESSED_BROADCAST_RULE_NAME = "addressed-broadcast";

  /// <summary>
  /// Converges a subscription on addressed delivery's two fixed correlation rules (#2847): <c>whizbang.to.&lt;recipient&gt;</c>
  /// = true and <c>whizbang.broadcast</c> = true, each a boolean (C13). Add before remove: both rules stand before any
  /// other rule (the match-all <c>$Default</c> included) is deleted, so every prefix of the call sequence admits at least
  /// what the subscription needs. Rules already in place are not written again; a rule of ours with the wrong filter is
  /// repaired in place. Correlation rules add no per-send charge.
  /// </summary>
  /// <param name="adminClient">The management-plane client.</param>
  /// <param name="topicName">The topic.</param>
  /// <param name="subscriptionName">The subscription.</param>
  /// <param name="recipient">The subscribing service's normalized name.</param>
  /// <param name="logger">Logger.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns><see langword="true"/> when the subscription is in the state wanted; <see langword="false"/> when a
  /// failure was logged (the subscription keeps whatever it matched).</returns>
  /// <docs>messaging/addressed-delivery#the-handshake</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusAddressedRulesTests.cs</tests>
  internal static async Task<bool> ApplyAddressedRulesAsync(
      IServiceBusAdminClient adminClient,
      string topicName,
      string subscriptionName,
      string recipient,
      ILogger logger,
      CancellationToken cancellationToken) {
    (string Name, string Property)[] desired = [
      (ADDRESSED_TO_SELF_RULE_NAME, AddressedDeliveryHeaders.RecipientFor(recipient)),
      (ADDRESSED_BROADCAST_RULE_NAME, AddressedDeliveryHeaders.BROADCAST),
    ];
    try {
      var existing = new List<RuleProperties>();
      await foreach (var rule in adminClient.GetRulesAsync(topicName, subscriptionName, cancellationToken)) {
        existing.Add(rule);
      }
      foreach (var (name, property) in desired) {
        var ours = existing.Find(rule => rule.Name == name);
        if (ours is null) {
          await _createOrRepairAddressedAsync(adminClient, topicName, subscriptionName, name, property, cancellationToken);
        } else if (!_isAddressedRule(ours.Filter, property)) {
          ours.Filter = _addressedFilter(property);
          await adminClient.UpdateRuleAsync(topicName, subscriptionName, ours, cancellationToken);
        }
      }
      // Both rules stand: everything else goes, the match-all $Default first among them.
      foreach (var other in existing.Where(rule => rule.Name is not (ADDRESSED_TO_SELF_RULE_NAME or ADDRESSED_BROADCAST_RULE_NAME))) {
        try {
          await adminClient.DeleteRuleAsync(topicName, subscriptionName, other.Name, cancellationToken);
        } catch (RequestFailedException ex) when (ex.Status == 404) {
          // Removed by another instance between the read and the delete: the state this call wanted.
        }
      }
      LogAddressedRules(logger, topicName, subscriptionName, recipient);
      return true;
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogAddressedRulesFailed(logger, ex, topicName, subscriptionName);
      return false;
    }
  }

  private static CorrelationRuleFilter _addressedFilter(string property) {
    var filter = new CorrelationRuleFilter();
    filter.ApplicationProperties[property] = true;
    return filter;
  }

  private static bool _isAddressedRule(RuleFilter filter, string property) =>
    filter is CorrelationRuleFilter correlation
    && correlation.ApplicationProperties.Count == 1
    && correlation.ApplicationProperties.TryGetValue(property, out var value)
    && value is true;

  /// <summary>Creates one addressed rule, or repairs it in place when another instance created it first.</summary>
  private static async Task _createOrRepairAddressedAsync(
      IServiceBusAdminClient adminClient, string topicName, string subscriptionName, string name, string property,
      CancellationToken cancellationToken) {
    try {
      await adminClient.CreateRuleAsync(topicName, subscriptionName, new CreateRuleOptions(name, _addressedFilter(property)), cancellationToken);
    } catch (RequestFailedException ex) when (ex.Status == 409) {
      await foreach (var rule in adminClient.GetRulesAsync(topicName, subscriptionName, cancellationToken)) {
        if (rule.Name == name) {
          rule.Filter = _addressedFilter(property);
          await adminClient.UpdateRuleAsync(topicName, subscriptionName, rule, cancellationToken);
        }
      }
    }
  }

  [LoggerMessage(EventId = 6, Level = LogLevel.Information,
    Message = "Subscription {TopicName}/{SubscriptionName} admits what is addressed to {Recipient} or broadcast, by two correlation rules")]
  private static partial void LogAddressedRules(ILogger logger, string topicName, string subscriptionName, string recipient);

  [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
    Message = "Failed to apply the addressed rules to {TopicName}/{SubscriptionName}; the subscription keeps delivering what its current rules match, and the listener ignores what is not for it")]
  private static partial void LogAddressedRulesFailed(ILogger logger, Exception exception, string topicName, string subscriptionName);

  /// <summary>The match-all <c>$Default</c> rule every subscription is created with.</summary>
  private const string DEFAULT_RULE_NAME = "$Default";

  /// <summary>Removes the match-all <c>$Default</c> rule; one another instance already removed is the state wanted.</summary>
  private static async Task _removeMatchAllDefaultAsync(
      IServiceBusAdminClient adminClient,
      string topicName,
      string subscriptionName,
      CancellationToken cancellationToken) {
    try {
      await adminClient.DeleteRuleAsync(topicName, subscriptionName, DEFAULT_RULE_NAME, cancellationToken);
    } catch (RequestFailedException ex) when (ex.Status == 404) {
      // Removed by another instance between the read and the delete: the state this call wanted.
    }
  }

  /// <summary>Restores the match-all <c>$Default</c> rule; one another instance restored first is the state wanted.</summary>
  private static async Task _restoreMatchAllDefaultAsync(
      IServiceBusAdminClient adminClient,
      string topicName,
      string subscriptionName,
      CancellationToken cancellationToken) {
    try {
      await adminClient.CreateRuleAsync(
        topicName, subscriptionName, new CreateRuleOptions(DEFAULT_RULE_NAME, new TrueRuleFilter()), cancellationToken);
    } catch (RequestFailedException ex) when (ex.Status == 409) {
      // Restored by another instance between the read and the create: the state this call wanted.
    }
  }

  /// <summary>Creates the excluded-event-types rule, or replaces it in place when another instance created it first.</summary>
  private static async Task _createOrUpdateAsync(
      IServiceBusAdminClient adminClient,
      string topicName,
      string subscriptionName,
      string expression,
      CancellationToken cancellationToken) {
    try {
      await adminClient.CreateRuleAsync(
        topicName, subscriptionName,
        new CreateRuleOptions(EXCLUDED_EVENT_TYPES_RULE_NAME, new SqlRuleFilter(expression)), cancellationToken);
    } catch (RequestFailedException ex) when (ex.Status == 409) {
      // Created by another instance between the read and the create: read it back and replace its filter in place.
      await foreach (var rule in adminClient.GetRulesAsync(topicName, subscriptionName, cancellationToken)) {
        if (rule.Name == EXCLUDED_EVENT_TYPES_RULE_NAME) {
          rule.Filter = new SqlRuleFilter(expression);
          await adminClient.UpdateRuleAsync(topicName, subscriptionName, rule, cancellationToken);
        }
      }
    }
  }

  /// <summary>True for a filter that matches every message: the true filter, or the SQL filter <c>1=1</c>.</summary>
  /// <remarks>The SDK's <see cref="TrueRuleFilter"/> is a <see cref="SqlRuleFilter"/> whose expression is <c>1=1</c>.</remarks>
  private static bool _isMatchAll(RuleFilter filter) =>
    filter is SqlRuleFilter sql && sql.SqlExpression.Replace(" ", "", StringComparison.Ordinal) == "1=1";

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Event subscription {TopicName}/{SubscriptionName} excludes no event types: the broker delivers every event on the topic")]
  private static partial void LogDeliversEveryEvent(ILogger logger, string topicName, string subscriptionName);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Event subscription {TopicName}/{SubscriptionName} excludes event types at the broker with rule '{SqlExpression}'")]
  private static partial void LogExcludes(ILogger logger, string topicName, string subscriptionName, string sqlExpression);

  [LoggerMessage(EventId = 3, Level = LogLevel.Warning,
    Message = "Event subscription {TopicName}/{SubscriptionName} keeps rule '{RuleName}', which the excluded event types rule does not manage; it can still deliver an excluded type")]
  private static partial void LogForeignRuleRemains(ILogger logger, string topicName, string subscriptionName, string ruleName);

  [LoggerMessage(EventId = 4, Level = LogLevel.Error,
    Message = "Event subscription {TopicName}/{SubscriptionName} excludes {Count} event types, a rule of {Length} characters, over the broker's {Limit}-character limit for a SQL filter; nothing is excluded and the subscription receives every event. Exclude fewer types on this topic")]
  private static partial void LogExclusionTooLong(ILogger logger, string topicName, string subscriptionName, int count, int length, int limit);

  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "Failed to apply the excluded event types rule to {TopicName}/{SubscriptionName}; the subscription keeps delivering what its current rules match")]
  private static partial void LogExclusionFailed(ILogger logger, Exception exception, string topicName, string subscriptionName);

  /// <summary>True when the subscription's rules are exactly the desired SqlFilter rules, and nothing else.</summary>
  private static bool _alreadyConverged(List<RuleProperties> existingRules, List<(string Name, string Expression)> desired) =>
    existingRules.Count == desired.Count
    && desired.All(rule => existingRules.Exists(existing =>
      existing.Name == rule.Name
      && existing.Filter is SqlRuleFilter filter
      && filter.SqlExpression == rule.Expression));
}
