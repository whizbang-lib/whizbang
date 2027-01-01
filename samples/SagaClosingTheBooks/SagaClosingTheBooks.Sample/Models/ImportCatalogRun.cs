// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Sagas.Models;

namespace SagaClosingTheBooks.Sample.Models;

/// <summary>
/// One catalog import run, as a dashboard shows it: the saga's status and counts from <see cref="BaseSagaModel"/>, and
/// each product's item. The run's id is <see cref="BaseSagaModel.Id"/>, which the row is keyed by.
/// </summary>
public class ImportCatalogRun : BaseSagaModel {
  /// <summary>Each product the run imports.</summary>
  public List<SagaItemModel> Items { get; set; } = [];
}
