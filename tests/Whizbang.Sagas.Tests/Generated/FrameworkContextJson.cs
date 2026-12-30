// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Whizbang.Core.Serialization;

namespace Whizbang.Sagas.Tests.Generated;

/// <summary>
/// The JSON metadata a host serializes a framework message with: the combined options, where the context the build
/// generated for Whizbang.Sagas answers for its messages (#3248).
/// </summary>
internal static class FrameworkContextJson {
  private static readonly JsonSerializerOptions _options = JsonContextRegistry.CreateCombinedOptions();

  /// <summary>The metadata for <typeparamref name="T"/>.</summary>
  public static JsonTypeInfo<T> Of<T>() => (JsonTypeInfo<T>)_options.GetTypeInfo(typeof(T));
}
