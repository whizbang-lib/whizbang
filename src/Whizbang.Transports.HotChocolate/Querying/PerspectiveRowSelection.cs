// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate.Execution;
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
  /// <remarks>
  /// Read from the operation HotChocolate compiled, whose selection sets have every fragment (named or inline, nested
  /// or not) already resolved into the fields it selects, so no syntax is walked here.
  /// </remarks>
  public static PerspectiveRowParts Of(IResolverContext context) => _parts(context.Operation, context.Selection);

  // Every field selected anywhere below, so a row part is read when any selection under the field names it: the field's
  // own rows, a connection's nodes and edges alike.
  private static PerspectiveRowParts _parts(IOperation operation, ISelection selection) {
    var parts = PerspectiveRowParts.None;
    foreach (var type in operation.GetPossibleTypes(selection)) {
      foreach (var child in operation.GetSelectionSet(selection, type).GetSelections()) {
        parts |= child.Field.Name switch {
          "data" => PerspectiveRowParts.Data,
          "scope" => PerspectiveRowParts.Scope,
          "metadata" => PerspectiveRowParts.Metadata,
          _ => PerspectiveRowParts.None,
        };
        if (!child.IsLeaf) {
          parts |= _parts(operation, child);
        }
      }
    }
    return parts;
  }
}
