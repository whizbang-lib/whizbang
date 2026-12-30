// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Threading.Tasks;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2814: a quiet answer (the origin holds nothing to report in the window) seals the window only when this service holds
/// nothing there either. The origin reports only the types it owns (#2008), so the local side is read by the same rule:
/// a window whose local events are all of types the origin does not report (types another service owns, or types outside
/// every domain the origin announced) holds nothing the origin could answer for, and seals. Before, such a window never
/// sealed, and the seal stopped at the first one.
/// </summary>
/// <docs>resilience/stream-integrity#a-quiet-answer-is-read-by-the-origins-ownership</docs>
public partial class IntegrityManifestReceptorTests {
  private const string SHARED_TYPE = "Shared.Contracts.Notice, Shared.Contracts";
  private const string ORIGIN_TYPE = "Origin.Contracts.Placed, Origin.Contracts";

  private static IntegrityDomainClaim _claim(System.Guid owner, string domain, string name) =>
    new() { Domain = domain, OwnerServiceId = owner, OwnerServiceName = name };

  [Test]
  public async Task ManifestReceptor_AQuietWindowHoldingOnlyTypesAnotherServiceOwns_SealsAsync() {
    var (coordinator, transport, receptor) = _consumer(seal: 2_500_000, local: [_typeDigest(SHARED_TYPE, 41, 42, 5)]);
    coordinator.Claims = [_claim(TrackedGuid.New().Value, "Shared.Contracts", "shared-svc")];

    await receptor.HandleAsync(_cappedAnswer(coordinator, [], since: 2_500_000, through: 3_000_000));

    await Assert.That(coordinator.SealAdvancedTo).IsEqualTo(3_000_000L)
      .Because("the origin reports none of another owner's types, so holding them here is not a difference");
    await Assert.That(_requests(transport)).Count().IsEqualTo(1).Because("and the walk goes on to the next window");
  }

  [Test]
  public async Task ManifestReceptor_AQuietWindowHoldingOnlyTypesOutsideTheOriginsAnnouncedDomains_SealsAsync() {
    // No service claims the shared namespace, but the origin announced the domains it owns, and it reports only those.
    var (coordinator, _, receptor) = _consumer(seal: 2_500_000, local: [_typeDigest(SHARED_TYPE, 41, 42, 5)]);
    coordinator.Claims = [_claim(coordinator.OriginId, "Origin.Contracts", "origin-svc")];

    await receptor.HandleAsync(_cappedAnswer(coordinator, [], since: 2_500_000, through: 3_000_000));

    await Assert.That(coordinator.SealAdvancedTo).IsEqualTo(3_000_000L);
  }

  [Test]
  public async Task ManifestReceptor_AQuietWindowHoldingATypeTheOriginOwns_DoesNotSealAsync() {
    var (coordinator, _, receptor) = _consumer(
      seal: 2_500_000, local: [_typeDigest(SHARED_TYPE, 41, 42, 5), _typeDigest(ORIGIN_TYPE, 7, 8, 1)]);
    coordinator.Claims = [_claim(coordinator.OriginId, "Origin.Contracts", "origin-svc")];

    await receptor.HandleAsync(_cappedAnswer(coordinator, [], since: 2_500_000, through: 3_000_000));

    await Assert.That(coordinator.SealAdvancedTo).IsNull()
      .Because("the origin would have reported its own type, so holding it here against a quiet answer is a difference");
  }

  /// <summary>
  /// #3345: a quiet answer names no bucket, so nothing disagreed with it and what this service held there was never asked
  /// about. Each held bucket of a type the origin reports is a surplus over an origin count of zero; the store decides whether
  /// the window is one sealed epoch.
  /// </summary>
  [Test]
  public async Task ManifestReceptor_AQuietWindowHoldingATypeTheOriginOwns_AsksAboutItAsASurplusOverZeroAsync() {
    var (coordinator, _, receptor) = _consumer(
      seal: 2_500_000, local: [_typeDigest(SHARED_TYPE, 41, 42, 5), _typeDigest(ORIGIN_TYPE, 7, 8, 3)]);
    coordinator.Claims = [_claim(coordinator.OriginId, "Origin.Contracts", "origin-svc")];

    await receptor.HandleAsync(_cappedAnswer(coordinator, [], since: 2_500_000, through: 3_000_000));

    var (since, until, buckets, _) = coordinator.SurplusAsks.Single();
    await Assert.That((since, until)).IsEqualTo((2_500_000L, 3_000_000L));
    await Assert.That(buckets.Select(b => $"{b.EventType}|{b.OriginCount}|{b.HeldCount}").ToList()).IsEquivalentTo([$"{ORIGIN_TYPE}|0|3"])
      .Because("only of the types the origin reports; another owner's are no difference");
  }

  [Test]
  public async Task ManifestReceptor_AQuietWindow_FromAnOriginThatAnnouncedNoDomains_CountsEveryLocalTypeAsync() {
    // An origin with no owned domains reports every type it holds, so every unowned local type still counts.
    var (coordinator, _, receptor) = _consumer(seal: 2_500_000, local: [_typeDigest(SHARED_TYPE, 41, 42, 5)]);

    await receptor.HandleAsync(_cappedAnswer(coordinator, [], since: 2_500_000, through: 3_000_000));

    await Assert.That(coordinator.SealAdvancedTo).IsNull();
  }
}
