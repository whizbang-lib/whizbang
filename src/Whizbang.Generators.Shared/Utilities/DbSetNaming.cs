// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Whizbang.Generators.Shared.Utilities;

/// <summary>
/// Gives each model of one context a DbSet property name no other model of that context has (#2671).
/// </summary>
/// <remarks>
/// <para>
/// Every model starts at its preferred name, the one it has always had. While two models claim one name, each of
/// them moves on to its next candidate (<see cref="TypeNameUtilities.GetDbSetPropertyNameCandidates"/>): a model
/// that collided never compiled, so renaming it breaks no caller, and a model no other claims keeps its name.
/// </para>
/// <para>
/// Models no candidate tells apart, such as one nested type closed over two type arguments, keep the last name in
/// the order of their fully qualified types: the first as it is, the next with <c>2</c>, then <c>3</c>, skipping
/// any number another model already holds. The result depends only on the set of models, never on the order the
/// compiler found them in.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/table-naming#dbset-names</docs>
/// <tests>tests/Whizbang.Generators.Tests/DbSetNamingTests.cs</tests>
public static class DbSetNaming {
  /// <summary>Assigns each model its DbSet property name.</summary>
  /// <param name="models">Each model's key (its fully qualified type, unique) and its candidates, most preferred first.</param>
  /// <returns>The name of each model, by key.</returns>
  public static IReadOnlyDictionary<string, string> Assign(IReadOnlyList<(string Key, IReadOnlyList<string> Candidates)> models) {
    var level = models.ToDictionary(m => m.Key, _ => 0, StringComparer.Ordinal);
    var candidates = models.ToDictionary(m => m.Key, m => m.Candidates, StringComparer.Ordinal);
    string nameOf(string key) => candidates[key][level[key]];

    while (true) {
      var moved = false;
      foreach (var group in _collisions(level.Keys, nameOf)) {
        foreach (var key in group.Where(k => level[k] < candidates[k].Count - 1)) {
          level[key]++;
          moved = true;
        }
      }
      if (!moved) {
        break;
      }
    }

    var names = level.Keys.ToDictionary(k => k, nameOf, StringComparer.Ordinal);
    var taken = new HashSet<string>(names.Values, StringComparer.Ordinal);
    foreach (var group in _collisions(level.Keys, nameOf)) {
      foreach (var key in group.OrderBy(k => k, StringComparer.Ordinal).Skip(1)) {
        var number = 2;
        while (taken.Contains(names[key] + number.ToString(CultureInfo.InvariantCulture))) {
          number++;
        }
        names[key] += number.ToString(CultureInfo.InvariantCulture);
        taken.Add(names[key]);
      }
    }
    return names;
  }

  private static List<List<string>> _collisions(IEnumerable<string> keys, Func<string, string> nameOf) =>
    [.. keys
      .GroupBy(nameOf, StringComparer.Ordinal)
      .Where(g => g.Skip(1).Any())
      .OrderBy(g => g.Key, StringComparer.Ordinal)
      .Select(g => g.ToList())];
}
