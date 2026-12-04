// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Testing.ReadModels;

namespace Whizbang.Testing.Tests.ReadModels;

/// <summary>The matrix's failure (#2774): every failing layout, named in the message, each with what the body threw.</summary>
/// <code-under-test>src/Whizbang.Testing/ReadModels/StorageLayoutMatrixException.cs</code-under-test>
public class StorageLayoutMatrixExceptionTests {
  [Test]
  public async Task TheException_NamesEachFailingLayout_AndKeepsWhatEachThrewAsync() {
    var converted = new InvalidOperationException("no rows");
    var mid = new InvalidOperationException("half the rows");

    var exception = new StorageLayoutMatrixException([new(StorageLayout.MidConversion, mid), new(StorageLayout.Converted, converted)]);

    await Assert.That(exception.Layouts).IsEquivalentTo([StorageLayout.MidConversion, StorageLayout.Converted],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(exception.Failures[1].Value).IsSameReferenceAs(converted);
    await Assert.That(exception.InnerException).IsSameReferenceAs(mid);
    await Assert.That(exception.Message).Contains("MidConversion: half the rows");
    await Assert.That(exception.Message).Contains("Converted: no rows");
  }

  [Test]
  public async Task NoFailures_HasNoInnerException_AndNullFailures_ThrowAsync() {
    await Assert.That(new StorageLayoutMatrixException([]).InnerException).IsNull();
    await Assert.That(() => new StorageLayoutMatrixException((IReadOnlyList<KeyValuePair<StorageLayout, Exception>>)null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheStandardConstructors_CarryNoFailuresAsync() {
    var cause = new InvalidOperationException("cause");

    await Assert.That(new StorageLayoutMatrixException().Failures).IsEmpty();
    await Assert.That(new StorageLayoutMatrixException("m").Message).IsEqualTo("m");
    var wrapped = new StorageLayoutMatrixException("m", cause);
    await Assert.That(wrapped.InnerException).IsSameReferenceAs(cause);
    await Assert.That(wrapped.Layouts).IsEmpty();
  }
}
