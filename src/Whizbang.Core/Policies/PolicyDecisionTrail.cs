// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Serialization;

namespace Whizbang.Core.Policies;

/// <summary>
/// <tests>tests/Whizbang.Observability.Tests/PolicyDecisionTrailTests.cs:GetMatchedRules_ReturnsOnlyMatchedDecisionsAsync</tests>
/// <tests>tests/Whizbang.Observability.Tests/PolicyDecisionTrailTests.cs:GetMatchedRules_ReturnsEmptyWhenNoMatchesAsync</tests>
/// <tests>tests/Whizbang.Observability.Tests/PolicyDecisionTrailTests.cs:GetUnmatchedRules_ReturnsOnlyUnmatchedDecisionsAsync</tests>
/// <tests>tests/Whizbang.Observability.Tests/PolicyDecisionTrailTests.cs:GetUnmatchedRules_ReturnsEmptyWhenAllMatchedAsync</tests>
/// <tests>tests/Whizbang.Observability.Tests/PolicyDecisionTrailTests.cs:RecordDecision_AddsDecisionWithAllPropertiesAsync</tests>
/// <tests>tests/Whizbang.Observability.Tests/PolicyDecisionTrailTests.cs:Decisions_IsInitializedEmptyByDefaultAsync</tests>
/// <tests>tests/Whizbang.Observability.Tests/PolicyDecisionTrailTests.cs:GetMatchedRules_PreservesOrderAsync</tests>
/// <tests>tests/Whizbang.Observability.Tests/PolicyDecisionTrailTests.cs:GetUnmatchedRules_PreservesOrderAsync</tests>
/// Records policy decisions made during message processing for debugging and time-travel capabilities.
/// This trail flows with the message and can be inspected to understand why certain policies were applied.
/// </summary>
/// <docs>operations/infrastructure/policies</docs>
public class PolicyDecisionTrail {
  private readonly TimeProvider _timeProvider;

  /// <summary>
  /// Creates a trail that stamps each decision from the system clock.
  /// </summary>
  public PolicyDecisionTrail() : this(TimeProvider.System) {
  }

  /// <summary>
  /// Creates a trail that stamps each decision from <paramref name="timeProvider"/>, so a host or a
  /// test can supply the clock (for example a <c>FakeTimeProvider</c> that a test advances between
  /// decisions).
  /// </summary>
  /// <param name="timeProvider">The clock read when a decision is recorded.</param>
  /// <docs>operations/infrastructure/policies</docs>
  /// <tests>tests/Whizbang.Observability.Tests/PolicyDecisionTrailTests.cs:RecordDecision_AddsDecisionWithAllPropertiesAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetAllPolicyDecisions_MaintainsChronologicalOrderAsync</tests>
  public PolicyDecisionTrail(TimeProvider timeProvider) {
    ArgumentNullException.ThrowIfNull(timeProvider);
    _timeProvider = timeProvider;
  }

  /// <summary>
  /// List of all policy decisions made during processing.
  /// Init setter required for JSON deserialization.
  /// </summary>
  /// <tests>tests/Whizbang.Observability.Tests/PolicyDecisionTrailTests.cs:Decisions_IsInitializedEmptyByDefaultAsync</tests>
  /// <tests>tests/Whizbang.Packages.Component.Tests/JsonAbsentMemberDefaultTests.cs:EveryInitOnlyMemberOfASerializedType_KeepsItsDefault_WhenTheJsonLeavesItOutAsync</tests>
  [JsonPropertyName("d")]
  public List<PolicyDecision> Decisions { get; init => field = value ?? []; } = [];

  /// <summary>
  /// Records a policy decision with full context for debugging.
  /// </summary>
  /// <param name="policyName">Name of the policy being evaluated</param>
  /// <param name="rule">The specific rule that was evaluated</param>
  /// <param name="matched">Whether the rule matched</param>
  /// <param name="configuration">Configuration applied when rule matched</param>
  /// <param name="reason">Human-readable reason for the decision</param>
  /// <tests>tests/Whizbang.Observability.Tests/PolicyDecisionTrailTests.cs:RecordDecision_AddsDecisionWithAllPropertiesAsync</tests>
  public void RecordDecision(
      string policyName,
      string rule,
      bool matched,
      object? configuration,
      string reason
  ) {
    Decisions.Add(new PolicyDecision {
      PolicyName = policyName,
      Rule = rule,
      Matched = matched,
      Configuration = configuration,
      Reason = reason,
      Timestamp = _timeProvider.GetUtcNow()
    });
  }

  /// <summary>
  /// Gets only the decisions where rules matched.
  /// </summary>
  /// <tests>tests/Whizbang.Observability.Tests/PolicyDecisionTrailTests.cs:GetMatchedRules_ReturnsOnlyMatchedDecisionsAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/PolicyDecisionTrailTests.cs:GetMatchedRules_ReturnsEmptyWhenNoMatchesAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/PolicyDecisionTrailTests.cs:GetMatchedRules_PreservesOrderAsync</tests>
  public IEnumerable<PolicyDecision> GetMatchedRules() {
    return Decisions.Where(d => d.Matched);
  }

  /// <summary>
  /// Gets only the decisions where rules did not match.
  /// </summary>
  /// <tests>tests/Whizbang.Observability.Tests/PolicyDecisionTrailTests.cs:GetUnmatchedRules_ReturnsOnlyUnmatchedDecisionsAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/PolicyDecisionTrailTests.cs:GetUnmatchedRules_ReturnsEmptyWhenAllMatchedAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/PolicyDecisionTrailTests.cs:GetUnmatchedRules_PreservesOrderAsync</tests>
  public IEnumerable<PolicyDecision> GetUnmatchedRules() {
    return Decisions.Where(d => !d.Matched);
  }
}

/// <summary>
/// <tests>tests/Whizbang.Policies.Tests/PolicyDecisionTests.cs:PolicyDecision_ShouldStoreAllPropertiesAsync</tests>
/// <tests>tests/Whizbang.Policies.Tests/PolicyDecisionTests.cs:PolicyDecision_Equality_WithSameValues_ShouldBeEqualAsync</tests>
/// <tests>tests/Whizbang.Policies.Tests/PolicyDecisionTests.cs:PolicyDecision_Equality_WithDifferentValues_ShouldNotBeEqualAsync</tests>
/// <tests>tests/Whizbang.Policies.Tests/PolicyDecisionTests.cs:PolicyDecision_WithExpression_ShouldCreateNewInstanceAsync</tests>
/// <tests>tests/Whizbang.Policies.Tests/PolicyDecisionTests.cs:PolicyDecision_ToString_ShouldContainPropertyValuesAsync</tests>
/// <tests>tests/Whizbang.Policies.Tests/PolicyDecisionTests.cs:PolicyDecision_WithNullConfiguration_ShouldWorkAsync</tests>
/// Represents a single policy decision made during message processing.
/// </summary>
public record PolicyDecision {
  /// <summary>
  /// Name of the policy (e.g., "StreamSelection", "ExecutionStrategy")
  /// </summary>
  [JsonPropertyName("pn")]
  public required string PolicyName { get; init; }

  /// <summary>
  /// The rule that was evaluated (e.g., "Order.* → order-{id}")
  /// </summary>
  [JsonPropertyName("r")]
  public required string Rule { get; init; }

  /// <summary>
  /// Whether this rule matched
  /// </summary>
  [JsonPropertyName("m")]
  public required bool Matched { get; init; }

  /// <summary>
  /// Configuration applied (can be anything - stream key, executor type, etc.)
  /// </summary>
  [JsonPropertyName("c")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public object? Configuration { get; init; }

  /// <summary>
  /// Human-readable reason for the decision
  /// </summary>
  [JsonPropertyName("rs")]
  public required string Reason { get; init; }

  /// <summary>
  /// When this decision was made
  /// </summary>
  [JsonPropertyName("ts")]
  public required DateTimeOffset Timestamp { get; init; }
}
