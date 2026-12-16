// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// The registry of models that marked themselves deleted (#3063): every registered marker is read as one set, and reading
/// it copies nothing.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#upgrading-a-model-that-marked-itself-deleted</docs>
public class PerspectiveSoftDeleteMarkersTests {
  private sealed record MarkedModel;

  [Test]
  public async Task All_ReadAgainWithNothingRegistered_IsTheSameSet_AndARegistrationIsInTheNextReadAsync() {
    var name = $"MarkersTest.{Guid.CreateVersion7():N}";
    var before = PerspectiveSoftDeleteMarkers.All;
    await Assert.That(PerspectiveSoftDeleteMarkers.All).IsSameReferenceAs(before).Because("reading the markers copies nothing");

    PerspectiveSoftDeleteMarkers.Register(name, typeof(MarkedModel), "isDeleted", isBool: true);

    var marker = new PerspectiveSoftDeleteMarker(name, typeof(MarkedModel), "isDeleted", true);
    await Assert.That(PerspectiveSoftDeleteMarkers.All).Contains(marker);
    await Assert.That(before).DoesNotContain(marker).Because("a set already read does not change under its reader");
  }

  [Test]
  public async Task Register_RefusesAMissingNameModelOrJsonNameAsync() {
    await Assert.That(() => PerspectiveSoftDeleteMarkers.Register("", typeof(MarkedModel), "x", false)).Throws<ArgumentException>();
    await Assert.That(() => PerspectiveSoftDeleteMarkers.Register("p", null!, "x", false)).Throws<ArgumentNullException>();
    await Assert.That(() => PerspectiveSoftDeleteMarkers.Register("p", typeof(MarkedModel), "", false)).Throws<ArgumentException>();
  }
}
