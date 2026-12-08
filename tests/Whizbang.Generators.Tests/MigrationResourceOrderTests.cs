// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using Whizbang.Generators.Shared.Models;

namespace Whizbang.Generators.Tests;

/// <summary>
/// The EF Core generator emits the migrations a generated context runs in the order of the number each file name
/// starts with, then by the whole name: the order the Dapper driver runs them in. Ordering by the name as text put a
/// four-digit number such as <c>1006</c> between <c>099</c> and <c>100</c>.
/// </summary>
/// <code-under-test>src/Whizbang.Generators.Shared/Models/MigrationResourceOrder.cs</code-under-test>
/// <docs>contributors/data-engines/writing-migrations#numbering-and-order</docs>
public class MigrationResourceOrderTests {
  private static string[] _sorted(params string[] names) => [.. names.OrderBy(n => n, MigrationResourceOrder.Instance)];

  [Test]
  public async Task AFourDigitNumber_SortsAfterEveryThreeDigitNumberAsync() {
    await Assert.That(_sorted("1006_D.sql", "993_C.sql", "100_B.sql", "099_A.sql"))
      .IsEquivalentTo(["099_A.sql", "100_B.sql", "993_C.sql", "1006_D.sql"], CollectionOrdering.Matching);
  }

  [Test]
  public async Task NamesSharingANumber_KeepTheirNameOrderAsync() {
    await Assert.That(_sorted("044_PurgeOrphanInbox.sql", "042_PurgeOrphanInbox.sql", "040_ReconcileMessageTypeRegistry.sql",
        "042_FetchPendingPerspectiveEvents.sql", "040_FetchOutboxInboxBatch.sql"))
      .IsEquivalentTo(["040_FetchOutboxInboxBatch.sql", "040_ReconcileMessageTypeRegistry.sql",
        "042_FetchPendingPerspectiveEvents.sql", "042_PurgeOrphanInbox.sql", "044_PurgeOrphanInbox.sql"], CollectionOrdering.Matching);
  }

  [Test]
  public async Task ANumberWrittenWithMoreLeadingZeros_IsTheSameNumberAsync() {
    await Assert.That(_sorted("0041_B.sql", "040_A.sql", "40_C.sql", "1000_D.sql", "0999_E.sql"))
      .IsEquivalentTo(["040_A.sql", "40_C.sql", "0041_B.sql", "0999_E.sql", "1000_D.sql"], CollectionOrdering.Matching);
  }

  [Test]
  public async Task ANameThatIsOnlyANumber_OrAllZeros_IsOrderedByItsValueAsync() {
    await Assert.That(_sorted("1006", "993", "000_B.sql", "0_A.sql", "1_C.sql"))
      .IsEquivalentTo(["000_B.sql", "0_A.sql", "1_C.sql", "993", "1006"], CollectionOrdering.Matching)
      .Because("zeros alone are the number 0, and a name may end where its digits do");
  }

  [Test]
  public async Task APath_IsOrderedByItsFileNameAsync() {
    await Assert.That(_sorted("/repo/Migrations/1006_B.sql", "/repo/Migrations/993_A.sql"))
      .IsEquivalentTo(["/repo/Migrations/993_A.sql", "/repo/Migrations/1006_B.sql"], CollectionOrdering.Matching);
    await Assert.That(_sorted(@"C:\repo\Migrations\1006_B.sql", @"C:\repo\Migrations\993_A.sql"))
      .IsEquivalentTo([@"C:\repo\Migrations\993_A.sql", @"C:\repo\Migrations\1006_B.sql"], CollectionOrdering.Matching);
  }

  [Test]
  public async Task ANameWithoutANumber_IsOrderedByNameAgainstTheRestAsync() {
    await Assert.That(_sorted("README.sql", "1006_B.sql", "-first.sql", "993_A.sql"))
      .IsEquivalentTo(["-first.sql", "993_A.sql", "1006_B.sql", "README.sql"], CollectionOrdering.Matching);
  }

  [Test]
  public async Task Null_SortsFirst_AndEqualsOnlyNullAsync() {
    await Assert.That(MigrationResourceOrder.Instance.Compare(null, "001_A.sql")).IsLessThan(0);
    await Assert.That(MigrationResourceOrder.Instance.Compare("001_A.sql", null)).IsGreaterThan(0);
    await Assert.That(MigrationResourceOrder.Instance.Compare(null, null)).IsEqualTo(0);
    await Assert.That(MigrationResourceOrder.Instance.Compare("1006_A.sql", "1006_A.sql")).IsEqualTo(0);
  }
}
