// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>The life a perspective write lands on, carried beside the write for that row only (#3063).</summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
public class PerspectiveRowLifeTests {
  [Test]
  public async Task Begin_AppliesToThatRowOnly_UntilTheHandleIsDisposedAsync() {
    var row = Guid.CreateVersion7();
    var other = Guid.CreateVersion7();
    var write = new PerspectiveLifeWrite(PerspectiveLives.LiveKey, Guid.CreateVersion7(), DateTimeOffset.UnixEpoch);

    await Assert.That(PerspectiveRowLife.For(row)).IsNull();
    using (PerspectiveRowLife.Begin(row, write)) {
      await Assert.That(PerspectiveRowLife.For(row)).IsEqualTo(write);
      await Assert.That(PerspectiveRowLife.For(other)).IsNull().Because("a life names one row; any other row is written live");
    }
    await Assert.That(PerspectiveRowLife.For(row)).IsNull();
  }

  [Test]
  public async Task Begin_Nested_RestoresTheOuterLifeOnDisposeAsync() {
    var row = Guid.CreateVersion7();
    var outer = new PerspectiveLifeWrite(null, PerspectiveLives.LiveKey, null);
    var inner = new PerspectiveLifeWrite(PerspectiveLives.LiveKey, Guid.CreateVersion7(), DateTimeOffset.UnixEpoch);

    using (PerspectiveRowLife.Begin(row, outer)) {
      using (PerspectiveRowLife.Begin(row, inner)) {
        await Assert.That(PerspectiveRowLife.For(row)).IsEqualTo(inner);
      }
      await Assert.That(PerspectiveRowLife.For(row)).IsEqualTo(outer);
    }
  }

  [Test]
  public async Task ALifeWrite_SaysWhetherItInserts_AndWhetherItLeavesTheRecordDeletedAsync() {
    var deleting = Guid.CreateVersion7();

    var insertDeleted = new PerspectiveLifeWrite(null, deleting, DateTimeOffset.UnixEpoch);
    var delete = new PerspectiveLifeWrite(PerspectiveLives.LiveKey, deleting, DateTimeOffset.UnixEpoch);
    var undelete = new PerspectiveLifeWrite(deleting, PerspectiveLives.LiveKey, null);
    var newLife = new PerspectiveLifeWrite(null, PerspectiveLives.LiveKey, null);

    await Assert.That(insertDeleted.Inserts).IsTrue();
    await Assert.That(insertDeleted.LeavesDeleted).IsTrue();
    await Assert.That(delete.Inserts).IsFalse();
    await Assert.That(delete.LeavesDeleted).IsTrue();
    await Assert.That(undelete.Inserts).IsFalse();
    await Assert.That(undelete.LeavesDeleted).IsFalse();
    await Assert.That(newLife.Inserts).IsTrue();
    await Assert.That(newLife.LeavesDeleted).IsFalse();
  }

  // The standard exception constructors name no table or stream: a caller that builds one without them still reads a
  // table of "" and an empty stream, never null.
  [Test]
  public async Task AKeyPendingException_BuiltWithoutATable_NamesNone_AndKeepsItsMessageAndCauseAsync() {
    var cause = new InvalidOperationException("cause");

    var plain = new PerspectiveLivesKeyPendingException();
    var withMessage = new PerspectiveLivesKeyPendingException("held");
    var withCause = new PerspectiveLivesKeyPendingException("held", cause);

    await Assert.That(plain.Message).Contains("(id, deleted_id)");
    await Assert.That(withMessage.Message).IsEqualTo("held");
    await Assert.That(withCause.InnerException).IsSameReferenceAs(cause);
    foreach (var held in new[] { plain, withMessage, withCause }) {
      await Assert.That(held.Table).IsEqualTo(string.Empty);
      await Assert.That(held.StreamId).IsEqualTo(Guid.Empty);
    }
  }
}
