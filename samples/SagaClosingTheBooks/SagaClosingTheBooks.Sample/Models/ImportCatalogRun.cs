// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Sagas.Models;

namespace SagaClosingTheBooks.Sample.Models;

/// <summary>
/// One catalog import run, as a dashboard shows it: the saga's status and counts from <see cref="BaseSagaModel"/>, and
/// each product's item.
/// </summary>
public class ImportCatalogRun : BaseSagaModel {
  /// <summary>The run's stream: the saga id every event of the run is stored on.</summary>
  [StreamId]
  public Guid RunId { get; set; }

  /// <summary>Each product the run imports.</summary>
  public List<SagaItemModel> Items { get; set; } = [];
}
