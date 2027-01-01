// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Testing.ReadModels;

/// <summary>
/// A storage state a read model's rows can be in (#2774). SQL that reads a read model has to read the same rows in
/// every one of them: a test that passes in one says nothing about the others.
/// </summary>
/// <docs>operations/testing/read-model-sql#the-storage-layout-matrix</docs>
/// <tests>tests/Whizbang.Testing.Integration.Tests/ReadModels/StorageLayoutMatrixTests.cs</tests>
public enum StorageLayout {
  /// <summary>Written before any storage option was turned on: every value where a build without it puts it.</summary>
  Unconverted = 0,

  /// <summary>An option turned on over existing rows, part way through converting them: some in each place.</summary>
  MidConversion = 1,

  /// <summary>Every row converted to the layout the model's attributes select.</summary>
  Converted = 2,

  /// <summary>The option turned off again and every row converted back.</summary>
  ConvertedBack = 3,
}
