// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>The absence a record's write records, carried beside the write for that record only (#3028 addendum A.7).</summary>
/// <docs>fundamentals/messaging/collective-events#absences</docs>
public class CollectiveRowAbsencesTests {
  [Test]
  public async Task Begin_AppliesToThatRowOnly_UntilTheHandleIsDisposed_AndRestoresAnOuterOneAsync() {
    var row = Guid.CreateVersion7();
    var other = Guid.CreateVersion7();
    var departure = new CollectiveRowAbsenceChange("Model", ["Type, Asm"], "Perspective") {
      Departure = new CollectiveAbsenceDeparture(CollectiveAbsenceKind.SoftDeleted, Guid.CreateVersion7(), "tenant-a", Guid.CreateVersion7(), 4),
    };
    var ret = new CollectiveRowAbsenceChange("Model", ["Type, Asm"], "Perspective") { ReturnEventId = Guid.CreateVersion7() };

    await Assert.That(CollectiveRowAbsences.For(row)).IsNull();
    using (CollectiveRowAbsences.Begin(row, departure)) {
      using (CollectiveRowAbsences.Begin(row, ret)) {
        await Assert.That(CollectiveRowAbsences.For(row)).IsSameReferenceAs(ret);
      }
      await Assert.That(CollectiveRowAbsences.For(row)).IsSameReferenceAs(departure);
      await Assert.That(CollectiveRowAbsences.For(other)).IsNull().Because("an absence names one record");
    }
    await Assert.That(CollectiveRowAbsences.For(row)).IsNull();
    await Assert.That((departure.ReturnEventId, ret.Departure)).IsEqualTo(((Guid?)null, (CollectiveAbsenceDeparture?)null));
  }

  [Test]
  public async Task Begin_RefusesNoChangeAsync() =>
    await Assert.That(() => CollectiveRowAbsences.Begin(Guid.CreateVersion7(), null!)).Throws<ArgumentNullException>();
}
