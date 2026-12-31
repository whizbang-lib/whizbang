// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Attributes;

/// <summary>
/// Says in which versions of its message a member exists, or which name it had in some of them, so one class can describe
/// every version. Both ends are inclusive. The message's current version is the highest one its members imply: a member last
/// used in version 4 means there is a version 5 without it.
/// </summary>
/// <remarks>
/// A member that isn't in every version must be nullable or have a default, and can't be <see langword="required"/>, because
/// documents of the other versions don't have it. Repeat the attribute for a member that was renamed more than once.
/// </remarks>
/// <example>
/// <code>
/// [InVersions(From = 2, Reason = "Promotions need to know which coupon was used")]
/// public string? CouponCode { get; init; }
///
/// [InVersions(Through = 3, Name = "CustomerName", Reason = "A buyer may not be a customer yet")]
/// public required string BuyerName { get; init; }
/// </code>
/// </example>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractFieldVersionTests.cs</tests>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = true, Inherited = true)]
public sealed class InVersionsAttribute : Attribute {
  /// <summary>The first version, or 0 for the message's first.</summary>
  public int From { get; set; }

  /// <summary>The last version, or 0 when the member is still in use.</summary>
  public int Through { get; set; }

  /// <summary>
  /// The JSON name the member had in these versions. It has its own name in the versions after them. Needs
  /// <see cref="Through"/>.
  /// </summary>
  public string? Name { get; set; }

  /// <summary>Why the version this makes exists. Copied into its message contract lock.</summary>
  public string? Reason { get; set; }
}
