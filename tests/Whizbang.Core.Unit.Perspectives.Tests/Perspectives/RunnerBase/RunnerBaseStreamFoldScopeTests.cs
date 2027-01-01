// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives.RunnerBase;

/// <summary>
/// The fold on read under the caller's scope (#2674): the model is answered only when the scope its row has after the
/// folded events passes the caller's, judged as the perspective would write that scope (the model's [InheritScope], a
/// scope event, the perspective's IPerspectiveScopeFor) and as a lens judges a stored row.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRunnerBase.StreamFold.cs</code-under-test>
/// <docs>fundamentals/perspectives/fold-on-read#scope</docs>
public class RunnerBaseStreamFoldScopeTests {
#pragma warning disable CA1859 // Use concrete types when possible for improved performance
  private static IPerspectiveStreamFold<RbModel> _fold(RbHarness harness) => harness.Runner;
#pragma warning restore CA1859

  [Test]
  public async Task FoldAsync_Unscoped_AnswersAnotherTenantsModelAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("a"), tenant: "tenant-b");

    var fold = await _fold(harness).FoldAsync(harness.StreamId, [], StreamFoldOptions.Unscoped);

    await Assert.That(fold.Model!.Marks).IsEqualTo("a");
  }

  [Test]
  public async Task FoldAsync_TheOldOverload_ReadsAcrossScopesAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("a"), tenant: "tenant-b");

    var model = await _fold(harness).FoldAsync(harness.StreamId, []);

    await Assert.That(model!.Marks).IsEqualTo("a");
  }

  [Test]
  public async Task FoldAsync_ARowOfAnotherTenant_IsNone_AndTheOwnerSeesItAsync() {
    var harness = new RbHarness();
    var only = harness.Add(harness.Marked("a"), tenant: "tenant-b");
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "A" }, only.MessageId.Value,
      only.LocalCommitSequence, scope: new PerspectiveScope { TenantId = "tenant-b" });

    var other = await _fold(harness).FoldAsync(harness.StreamId, [], _tenant("tenant-a"));
    var owner = await _fold(harness).FoldAsync(harness.StreamId, [], _tenant("tenant-b"));

    await Assert.That(other.Model).IsNull();
    await Assert.That(owner.Model!.Marks).IsEqualTo("A");
  }

  [Test]
  public async Task FoldAsync_ARowWithNoStoredTenant_IsNone_AsTheLensReadsItAsync() {
    var harness = new RbHarness();
    var only = harness.Add(harness.Marked("a"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "A" }, only.MessageId.Value,
      only.LocalCommitSequence, scope: new PerspectiveScope());

    var fold = await _fold(harness).FoldAsync(harness.StreamId, [], _tenant("tenant-a"));

    await Assert.That(fold.Model).IsNull()
      .Because("a lens's Tenant scope reads a row with no tenant as none, and the stream model reads it the same way");
  }

  [Test]
  public async Task FoldAsync_NoRow_AStreamAnotherTenantWrote_IsNone_AndTheWriterSeesItAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("a"), tenant: "tenant-b");
    _ = harness.Add(harness.Marked("b"), tenant: "tenant-b");

    var other = await _fold(harness).FoldAsync(harness.StreamId, [], _tenant("tenant-a"));
    var writer = await _fold(harness).FoldAsync(harness.StreamId, [], _tenant("tenant-b"));

    await Assert.That(other.Model).IsNull()
      .Because("the row the perspective will write takes the tenant of the events that create it");
    await Assert.That(writer.Model!.Marks).IsEqualTo("ab");
  }

  [Test]
  public async Task FoldAsync_NoRow_EventsCarryingNoScope_AreNoneToAScopedReadAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("a"), hops: false);

    var fold = await _fold(harness).FoldAsync(harness.StreamId, [], _tenant("tenant-a"));

    await Assert.That(fold.Model).IsNull();
  }

  [Test]
  public async Task FoldAsync_PendingEventsOfAnotherTenant_AreNone_AndTheirOwnerSeesThemAsync() {
    var harness = new RbHarness();
    var pending = new PendingStreamEvent(TrackedGuid.New().Value, harness.Marked("p")) {
      Scope = new PerspectiveScope { TenantId = "tenant-b" },
    };

    var other = await _fold(harness).FoldAsync(harness.StreamId, [pending], _tenant("tenant-a"));
    var owner = await _fold(harness).FoldAsync(harness.StreamId, [pending], _tenant("tenant-b"));

    await Assert.That(other.Model).IsNull();
    await Assert.That(owner.Model!.Marks).IsEqualTo("p");
  }

  [Test]
  public async Task FoldAsync_APendingEventWithNoScope_KeepsTheScopeTheCommittedOnesSetAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("a"), tenant: "tenant-a");
    var pending = new PendingStreamEvent(TrackedGuid.New().Value, harness.Marked("p"));

    var fold = await _fold(harness).FoldAsync(harness.StreamId, [pending], _tenant("tenant-a"));

    await Assert.That(fold.Model!.Marks).IsEqualTo("ap");
  }

  [Test]
  public async Task FoldAsync_AnExistingRowKeepsItsTenant_ALaterEventOfAnotherTenantDoesNotMoveItAsync() {
    var harness = new RbHarness();
    var first = harness.Add(harness.Marked("a"), tenant: "tenant-a");
    _ = harness.Add(harness.Marked("b"), tenant: "tenant-b");
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "A" }, first.MessageId.Value,
      first.LocalCommitSequence, scope: new PerspectiveScope { TenantId = "tenant-a" });

    var owner = await _fold(harness).FoldAsync(harness.StreamId, [], _tenant("tenant-a"));
    var later = await _fold(harness).FoldAsync(harness.StreamId, [], _tenant("tenant-b"));

    await Assert.That(owner.Model!.Marks).IsEqualTo("Ab")
      .Because("a row's scope is set when it is created, so the perspective keeps tenant-a after the later event");
    await Assert.That(later.Model).IsNull();
  }

  [Test]
  public async Task FoldAsync_ATenantTheModelInheritsAlways_FollowsTheLatestEventAsync() {
    var harness = new RbHarness { Traits = new RbTraits { InheritScopeAlways = ScopeFields.Tenant } };
    var first = harness.Add(harness.Marked("a"), tenant: "tenant-a");
    _ = harness.Add(harness.Marked("b"), tenant: "tenant-b");
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "A" }, first.MessageId.Value,
      first.LocalCommitSequence, scope: new PerspectiveScope { TenantId = "tenant-a" });

    var former = await _fold(harness).FoldAsync(harness.StreamId, [], _tenant("tenant-a"));
    var latest = await _fold(harness).FoldAsync(harness.StreamId, [], _tenant("tenant-b"));

    await Assert.That(former.Model).IsNull();
    await Assert.That(latest.Model!.Marks).IsEqualTo("Ab");
  }

  [Test]
  public async Task FoldAsync_AScopeEvent_SetsTheScopeTheReadIsJudgedOnAsync() {
    var harness = new RbHarness();
    var first = harness.Add(harness.Marked("a"), tenant: "tenant-a");
    _ = harness.Add(new RbScoped { StreamId = harness.StreamId, Scope = new PerspectiveScope { TenantId = "tenant-b" } }, tenant: "tenant-a");
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "A" }, first.MessageId.Value,
      first.LocalCommitSequence, scope: new PerspectiveScope { TenantId = "tenant-a" });

    var former = await _fold(harness).FoldAsync(harness.StreamId, [], _tenant("tenant-a"));
    var moved = await _fold(harness).FoldAsync(harness.StreamId, [], _tenant("tenant-b"));

    await Assert.That(former.Model).IsNull();
    await Assert.That(moved.Model!.Marks).IsEqualTo("As");
  }

  [Test]
  public async Task FoldAsync_AScopeEvent_ThePerspectiveDecides_FromTheRowsScopeAsync() {
    // RbPerspective.ApplyScope keeps the current tenant and takes the proposed user.
    var harness = new RbHarness { Traits = new RbTraits { HasScopeInterface = true } };
    var first = harness.Add(harness.Marked("a"), tenant: "tenant-a");
    _ = harness.Add(new RbScoped { StreamId = harness.StreamId, Scope = new PerspectiveScope { TenantId = "tenant-b", UserId = "user-1" } });
    _ = harness.Add(new RbScoped { StreamId = harness.StreamId, Scope = new PerspectiveScope { TenantId = "tenant-c", UserId = "user-2" } });
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "A" }, first.MessageId.Value,
      first.LocalCommitSequence, scope: new PerspectiveScope { TenantId = "tenant-a" });

    var kept = await _fold(harness).FoldAsync(harness.StreamId, [], _tenantAndUser("tenant-a", "user-2"));
    var proposed = await _fold(harness).FoldAsync(harness.StreamId, [], _tenant("tenant-b"));

    await Assert.That(kept.Model!.Marks).IsEqualTo("Ass")
      .Because("the perspective kept the row's tenant through both scope events and took the last one's user");
    await Assert.That(proposed.Model).IsNull();
  }

  [Test]
  public async Task FoldAsync_AScopeEventOnANewStream_ThePerspectiveDecidesFromAnEmptyScopeAsync() {
    var harness = new RbHarness { Traits = new RbTraits { HasScopeInterface = true } };
    _ = harness.Add(new RbScoped { StreamId = harness.StreamId, Scope = new PerspectiveScope { TenantId = "tenant-b" } });

    var fold = await _fold(harness).FoldAsync(harness.StreamId, [], _tenant("tenant-b"));

    await Assert.That(fold.Model!.Marks).IsEqualTo("s")
      .Because("with no row, the perspective's current scope is empty, so it takes the proposed tenant");
  }

  [Test]
  public async Task FoldAsync_ARowWithNoRecordedPosition_IsStillJudgedOnItsStoredScopeAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("a"), tenant: "tenant-a");
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "stale" }, stampEventId: null,
      scope: new PerspectiveScope { TenantId = "tenant-b" });

    var fold = await _fold(harness).FoldAsync(harness.StreamId, [], _tenant("tenant-a"));

    await Assert.That(fold.Model).IsNull()
      .Because("the row exists and keeps its tenant, whatever the re-fold of its events reads");
  }

  [Test]
  public async Task FoldAsync_AStoreThatReadsNoScope_AnswersAScopedReadWithNoneAsync() {
    var harness = new RbHarness();
    harness.Rows.Versioned = false;
    var only = harness.Add(harness.Marked("a"), tenant: "tenant-a");
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "A" }, only.MessageId.Value,
      only.LocalCommitSequence, scope: new PerspectiveScope { TenantId = "tenant-a" });

    var scoped = await _fold(harness).FoldAsync(harness.StreamId, [], _tenant("tenant-a"));
    var unscoped = await _fold(harness).FoldAsync(harness.StreamId, [], StreamFoldOptions.Unscoped);

    await Assert.That(scoped.Model).IsNull()
      .Because("a store whose apply read carries no scope cannot show the row is the caller's, so the read fails closed");
    await Assert.That(unscoped.Model!.Marks).IsEqualTo("A");
  }

  [Test]
  public async Task FoldAsync_AStreamWithNoModel_IsNoneUnderAnyScopeAsync() {
    var harness = new RbHarness();

    var fold = await _fold(harness).FoldAsync(harness.StreamId, [], _tenant("tenant-a"));

    await Assert.That(fold.Model).IsNull();
  }

  [Test]
  public async Task FoldAsync_RefusesNoOptionsAsync() {
    var harness = new RbHarness();

    await Assert.That(async () => await _fold(harness).FoldAsync(harness.StreamId, [], options: null!)).Throws<ArgumentNullException>();
  }

  private static StreamFoldOptions _tenant(string tenant) => new() {
    Scope = new ScopeFilterInfo { Filters = ScopeFilters.Tenant, TenantId = tenant, SecurityPrincipals = new HashSet<SecurityPrincipalId>() },
  };

  private static StreamFoldOptions _tenantAndUser(string tenant, string user) => new() {
    Scope = new ScopeFilterInfo {
      Filters = ScopeFilters.Tenant | ScopeFilters.User,
      TenantId = tenant,
      UserId = user,
      SecurityPrincipals = new HashSet<SecurityPrincipalId>(),
    },
  };
}
