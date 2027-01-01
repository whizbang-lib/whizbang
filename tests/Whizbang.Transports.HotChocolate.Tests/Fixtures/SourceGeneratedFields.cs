// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using HotChocolate.Types;

namespace Whizbang.Transports.HotChocolate.Tests.Fixtures;

/// <summary>
/// Reads whether HotChocolate's source generator wrote a field's resolver. HotChocolate marks such a field with an
/// internal flag and binds no resolver by reflection for it; a field bound from a C# member at run time lacks the flag,
/// which is the path that cannot run under native AOT (#3142). Reflection is fine here: this is a test.
/// </summary>
internal static class SourceGeneratedFields {
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Security Hotspot", "S3011:Reflection should not be used to increase accessibility of classes, methods, or fields", Justification = "A test reading HotChocolate's internal field flags; nothing public says whether a resolver was generated.")]
  internal static bool IsSourceGenerated(ObjectField field) {
    for (var type = field.GetType(); type is not null; type = type.BaseType) {
      var flags = type.GetProperty("Flags", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
      if (flags is not null) {
        return flags.GetValue(field)!.ToString()!.Contains("SourceGenerator", StringComparison.Ordinal);
      }
    }
    throw new InvalidOperationException("HotChocolate's field flags were not found; the check must be updated.");
  }
}
