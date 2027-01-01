// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Dapper.Custom;

namespace Whizbang.Data.Tests;

/// <summary>
/// The Dapper handler that reads a <see cref="TrackedGuid"/> back out of a uuid column.
/// <para>
/// The read goes through <c>FromExternal</c> because a value coming off a row was minted somewhere
/// else, possibly by another service and possibly long ago. Treating it as freshly generated would
/// assert a provenance the row never carried, and that provenance is what distinguishes an
/// identifier this process created from one it merely observed.
/// </para>
/// <para>
/// An unconvertible value throws rather than defaulting. A default identifier is far worse than a
/// failure here: it is a valid-looking key that silently collides with every other defaulted row.
/// </para>
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Custom/TrackedGuidHandler.cs</code-under-test>
public class TrackedGuidHandlerTests {

  [Test]
  public async Task AGuidFromARow_ReadsBackAsAnExternalIdentifierAsync() {
    var handler = new TrackedGuidHandler();
    var fromRow = Guid.CreateVersion7();

    var parsed = handler.Parse(fromRow);

    await Assert.That(parsed.Value).IsEqualTo(fromRow);
    await Assert.That(parsed).IsEqualTo(TrackedGuid.FromExternal(fromRow))
      .Because("a row's identifier was minted elsewhere, so claiming this process generated it "
             + "asserts a provenance the row never carried");
  }

  [Test]
  public async Task AValueItCannotConvert_FailsRatherThanDefaultingAsync() {
    var handler = new TrackedGuidHandler();

    await Assert.That(() => handler.Parse("not-a-guid"))
      .Throws<InvalidCastException>()
      .Because("a defaulted identifier is a valid-looking key that silently collides with every "
             + "other defaulted row, which is worse than a loud failure");
  }

  [Test]
  public async Task Parse_NullValue_ThrowsAnInvalidCastNamingNoTypeAsync() {
    // A null has no type to name; the failure is still a cast failure, not a null dereference.
    var handler = new TrackedGuidHandler();

    await Assert.That(() => handler.Parse(null!))
      .Throws<InvalidCastException>()
      .WithMessage("Cannot convert  to TrackedGuid");
  }

  [Test]
  public async Task UnderTheJit_LoadingTheDriver_RegistersTheHandlerWithDapperAsync() {
    // #3136: the module initializer registers the handler only where dynamic code is supported, so a native AOT
    // executable does not abort before Main. Every JIT process is such a place, and Dapper's runtime mapper there must
    // keep converting a TrackedGuid as it did before the guard.
    _ = new TrackedGuidHandler();

    await Assert.That(System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported).IsTrue();
    await Assert.That(global::Dapper.SqlMapper.HasTypeHandler(typeof(TrackedGuid))).IsTrue()
      .Because("a JIT consumer's own Dapper queries read and write a TrackedGuid through the handler the driver registers");
  }
}
