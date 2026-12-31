// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Whizbang.Generators.Contracts;

/// <summary>Tells a reason from a word put there to satisfy the rule that asks for one.</summary>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractCheckTests.cs</tests>
internal static class ContractReasons {
  private static readonly char[] _around = [' ', '\t', '\r', '\n', '.', ',', ';', ':', '!', '?', '-', '_', '*', '"', '\''];

  private static readonly HashSet<string> _empty = new(StringComparer.OrdinalIgnoreCase) {
    "", "todo", "tbd", "fixme", "wip", "reason", "reasons", "none", "na", "n/a", "x", "xx", "xxx", "test",
    "change", "changes", "changed", "update", "updates", "updated", "new version", "fix",
  };

  /// <summary>Whether <paramref name="reason"/> is more than blank or a placeholder.</summary>
  public static bool SaysSomething(string reason) => !_empty.Contains(reason.Trim(_around));
}
