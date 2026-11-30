// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2664: the whole-history walk position joined <see cref="IntegrityRepairDrainItem"/> without changing its published
/// shape. The nine-value constructor and the nine-value deconstruction a consumer compiled against still bind, and the
/// walk position is set by name, so package validation holds against the published release.
/// </summary>
[Category("Integrity")]
public class IntegrityRepairDrainItemShapeTests {
  [Test]
  public async Task ThePublishedNineValueShape_StillConstructsAndDeconstructs_AndTheWalkPositionIsSetByNameAsync() {
    var origin = Guid.Parse("01900000-0000-7000-8000-000000000001");
    var stream = Guid.Parse("01900000-0000-7000-8000-000000000002");
    var item = new IntegrityRepairDrainItem(origin, "tenant", "Contracts.TypeA", stream, 1, 2, null, "tp", null) { WalkAfter = 40 };

    var (o, tenant, type, s, from, until, missing, trace, request) = item;

    await Assert.That(o).IsEqualTo(origin);
    await Assert.That(tenant).IsEqualTo("tenant");
    await Assert.That(type).IsEqualTo("Contracts.TypeA");
    await Assert.That(s).IsEqualTo(stream);
    await Assert.That(from).IsEqualTo(1L);
    await Assert.That(until).IsEqualTo(2L);
    await Assert.That(missing).IsNull();
    await Assert.That(trace).IsEqualTo("tp");
    await Assert.That(request).IsNull();
    await Assert.That(item.WalkAfter).IsEqualTo(40L)
      .Because("the walk position is a named member, not a tenth positional value that would break the published shape");
  }
}
