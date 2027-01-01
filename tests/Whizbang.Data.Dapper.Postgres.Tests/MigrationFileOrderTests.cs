// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// Migrations run in the order of the number their file name starts with, then by the whole name. Ordering by the
/// name as text put a four-digit number such as <c>1006</c> between <c>099</c> and <c>100</c>, so the first migration
/// numbered past 999 would have run hundreds of migrations early, before the objects it redefines existed.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/MigrationFileOrder.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresMigrationProvider.cs</code-under-test>
/// <docs>contributors/data-engines/writing-migrations#numbering-and-order</docs>
[Category("Unit")]
public class MigrationFileOrderTests {
  private static string[] _sorted(params string[] names) => [.. names.Order(MigrationFileOrder.Instance)];

  [Test]
  public async Task AFourDigitNumber_SortsAfterEveryThreeDigitNumberAsync() {
    await Assert.That(_sorted("1006_D.sql", "993_C.sql", "100_B.sql", "099_A.sql"))
      .IsEquivalentTo(["099_A.sql", "100_B.sql", "993_C.sql", "1006_D.sql"], CollectionOrdering.Matching)
      .Because("1006 is a larger number than 993, whatever its first character");
  }

  [Test]
  public async Task NamesSharingANumber_KeepTheirNameOrderAsync() {
    await Assert.That(_sorted("044_PurgeOrphanInbox.sql", "042_PurgeOrphanInbox.sql", "040_ReconcileMessageTypeRegistry.sql",
        "042_FetchPendingPerspectiveEvents.sql", "040_FetchOutboxInboxBatch.sql"))
      .IsEquivalentTo(["040_FetchOutboxInboxBatch.sql", "040_ReconcileMessageTypeRegistry.sql",
        "042_FetchPendingPerspectiveEvents.sql", "042_PurgeOrphanInbox.sql", "044_PurgeOrphanInbox.sql"], CollectionOrdering.Matching)
      .Because("040, 042 and 044 have shipped twice each, and a database ran each pair in name order");
  }

  [Test]
  public async Task AReverseScript_StaysBesideItsForwardScriptAsync() {
    await Assert.That(_sorted("410_B.sql", "410_A.sql", "410_A.down.sql", "1006_X.down.sql", "1006_X.sql"))
      .IsEquivalentTo(["410_A.down.sql", "410_A.sql", "410_B.sql", "1006_X.down.sql", "1006_X.sql"], CollectionOrdering.Matching);
  }

  [Test]
  public async Task EveryShippedMigration_KeepsThePositionItAlreadyHadAsync() {
    var directory = Path.GetFullPath(Path.Combine(
      AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Whizbang.Data.Postgres", "Migrations"));
    var shipped = Directory.GetFiles(directory, "*.sql").Select(Path.GetFileName).Cast<string>()
      .Where(n => n.Split('_')[0].Length == 3).ToList();

    await Assert.That(shipped.Count).IsGreaterThan(700).Because("a positive control: the corpus was read");
    await Assert.That(shipped.Order(MigrationFileOrder.Instance).ToList())
      .IsEquivalentTo(shipped.Order(StringComparer.Ordinal).ToList(), CollectionOrdering.Matching)
      .Because("every three-digit number is zero-padded, so its numeric order is its name order and no database "
        + "sees an existing migration move");
  }

  [Test]
  public async Task ANumberWrittenWithMoreLeadingZeros_IsTheSameNumberAsync() {
    await Assert.That(_sorted("0041_B.sql", "040_A.sql", "40_C.sql", "1000_D.sql", "0999_E.sql"))
      .IsEquivalentTo(["040_A.sql", "40_C.sql", "0041_B.sql", "0999_E.sql", "1000_D.sql"], CollectionOrdering.Matching)
      .Because("the value decides first; two spellings of one value fall back to name order");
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
    await Assert.That(MigrationFileOrder.Instance.Compare(null, "001_A.sql")).IsLessThan(0);
    await Assert.That(MigrationFileOrder.Instance.Compare("001_A.sql", null)).IsGreaterThan(0);
    await Assert.That(MigrationFileOrder.Instance.Compare(null, null)).IsEqualTo(0);
    await Assert.That(MigrationFileOrder.Instance.Compare("1006_A.sql", "1006_A.sql")).IsEqualTo(0);
  }

  [Test]
  public async Task TheProvider_ListsMigrationsInRunOrderAsync() {
    var names = new PostgresMigrationProvider(typeof(MigrationFileOrderTests).Assembly).GetMigrations().Select(m => m.Name);

    await Assert.That(names).IsEquivalentTo([
      "040_FetchOutboxInboxBatch", "040_ReconcileMessageTypeRegistry", "042_FetchPendingPerspectiveEvents",
      "042_PurgeOrphanInbox", "044_PurgeOrphanInbox", "099_BeforeTheHundreds", "100_TheFirstHundred",
      "993_TheLastThreeDigitNumber", "1006_TheFirstFourDigitNumber"], CollectionOrdering.Matching)
      .Because("the provider's list is the order both the ledger and the redefinition closure run in");
  }
}
