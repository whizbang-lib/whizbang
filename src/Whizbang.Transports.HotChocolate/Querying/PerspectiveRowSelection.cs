// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate.Language;
using HotChocolate.Resolvers;
using Whizbang.Core.Querying;

namespace Whizbang.Transports.HotChocolate.Querying;

/// <summary>
/// The parts of a perspective row a request selects (#3166): the model's document, the scope document and the metadata
/// document are read only when a selection names them, through fragments as well; the row's own columns always.
/// </summary>
/// <docs>apis/graphql/query-engines</docs>
/// <tests>tests/Whizbang.Transports.HotChocolate.Postgres.Integration.Tests/Baseline/LensQueryBaselineTests.cs</tests>
internal static class PerspectiveRowSelection {
  /// <summary>The row parts the field being resolved selects.</summary>
  /// <param name="context">The resolver context.</param>
  /// <returns>The parts.</returns>
  public static PerspectiveRowParts Of(IResolverContext context) {
    var fragments = context.Operation.Document.Definitions.OfType<FragmentDefinitionNode>()
      .ToDictionary(f => f.Name.Value, StringComparer.Ordinal);
    var parts = PerspectiveRowParts.None;
    foreach (var node in context.Selection.SyntaxNodes) {
      parts |= _parts(node.Node.SelectionSet, fragments, new HashSet<string>(StringComparer.Ordinal));
    }
    return parts;
  }

  // Every field named anywhere below, so a row part is read when any selection under the field names it: the field's
  // own rows, a connection's nodes and edges alike.
  private static PerspectiveRowParts _parts(
      SelectionSetNode? set, Dictionary<string, FragmentDefinitionNode> fragments, HashSet<string> visited) {
    var parts = PerspectiveRowParts.None;
    if (set is null) {
      return parts;
    }
    foreach (var selection in set.Selections) {
      switch (selection) {
        case FieldNode field:
          parts |= field.Name.Value switch {
            "data" => PerspectiveRowParts.Data,
            "scope" => PerspectiveRowParts.Scope,
            "metadata" => PerspectiveRowParts.Metadata,
            _ => PerspectiveRowParts.None,
          };
          parts |= _parts(field.SelectionSet, fragments, visited);
          break;
        case InlineFragmentNode inline:
          parts |= _parts(inline.SelectionSet, fragments, visited);
          break;
        case FragmentSpreadNode spread when visited.Add(spread.Name.Value) && fragments.TryGetValue(spread.Name.Value, out var fragment):
          parts |= _parts(fragment.SelectionSet, fragments, visited);
          break;
      }
    }
    return parts;
  }
}
