// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Querying;

namespace Whizbang.Core.Tests.Querying;

/// <summary>
/// In a service with no protected members anywhere, the protected-member guard hands the query back untouched (#3166).
/// </summary>
/// <remarks>
/// <see cref="ProtectedTypes"/> is process-wide and has no reset, and the perspective test process registers protected
/// models; this project's process registers none, so the guard's early return is exercised here. The test first proves
/// that, so it cannot pass in a process where the return is never taken.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Querying/PerspectiveProtectedQuery.cs</code-under-test>
public class PerspectiveProtectedQueryWithoutProtectedTypesTests {
  private sealed class Model;

  [Test]
  public async Task WithNoProtectedTypesRegistered_TheQueryIsReturnedAsItIsAsync() {
    var member = new PerspectiveQueryMember("Secret", "Secret", typeof(string), PerspectiveQueryMemberShape.Scalar);
    var query = new PerspectiveQuery(new QueryComparison(new QueryMemberPath(PerspectiveRowPart.Data, [member]), QueryComparisonOperator.Equal, "s"), []);

    await Assert.That(ProtectedTypes.Any).IsFalse().Because("this process registers no protected type, or the early return is not what runs");
    await Assert.That(PerspectiveProtectedQuery.Guard(typeof(Model), query, ProtectedStorage.Ciphertext)).IsSameReferenceAs(query);
  }
}
