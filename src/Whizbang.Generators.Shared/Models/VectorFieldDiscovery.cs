// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq;
using Microsoft.CodeAnalysis;

namespace Whizbang.Generators.Shared.Models;

/// <summary>
/// What a <c>[VectorField]</c> attribute declares beyond its index settings, asked the same way by every generator
/// that reads it (the schema generators of both drivers, the EF Core model configuration and the runner), so they
/// cannot disagree about a field.
/// </summary>
/// <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
/// <tests>tests/Whizbang.Generators.Tests/SharedVectorFieldGenerationTests.cs</tests>
public static class VectorFieldDiscovery {
  /// <summary>Whether the attribute declares <c>Shared = true</c> (#2629); a field without it keeps its vector in the row.</summary>
  public static bool IsShared(AttributeData attribute) =>
    attribute.NamedArguments.Any(a => a.Key == "Shared" && Equals(a.Value.Value, true));
}
