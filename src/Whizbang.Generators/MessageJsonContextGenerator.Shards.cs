// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators;

/// <summary>
/// Spreads the generated context's type metadata factories over shard classes of bounded size (#2856).
/// </summary>
/// <remarks>
/// <para>The runtime allows at most 65,535 methods in one type, and a type over that fails to load: the whole assembly's
/// <c>GetTypes()</c> throws. Every non-capturing lambda a factory declares (a property getter or setter, a
/// <c>ShouldSerialize</c>, an object creator) becomes a method of its containing type's compiler-generated lambda class,
/// so when every factory lived in <c>MessageJsonContext</c> one class held them all, and a large contracts assembly
/// crossed the limit.</para>
/// <para>Each factory now lives in a nested shard class, and a shard is closed once its estimated method count would pass
/// <see cref="SHARD_METHOD_BUDGET"/>, so each shard and its lambda class stay far below the limit however many types an
/// assembly declares. The context keeps one field per shard, created on first use, and its dispatch calls each factory
/// through the field of the shard that holds it, so the context's own method count does not grow with the types.</para>
/// </remarks>
/// <docs>extending/source-generators/json-contexts</docs>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextShardingTests.cs</tests>
public partial class MessageJsonContextGenerator {
  /// <summary>
  /// The most methods a shard may be estimated to hold before the next factory starts a new shard: an eighth of the
  /// runtime's per-type limit, so the estimate's imprecision can never matter. A single factory larger than this (a type
  /// with thousands of members) is given a shard of its own.
  /// </summary>
  private const int SHARD_METHOD_BUDGET = 8_192;

  /// <summary>
  /// The factories, in the order they are added, divided into shards, and the shard holding each factory by name.
  /// </summary>
  private sealed class JsonMetadataShards {
    // A factory the context dispatches to: the shard declares it internal so the context can call it.
    private const string ENTRY_DECLARATION = "internal JsonTypeInfo<";
    private const string ENTRY_PARAMETERS = "(JsonSerializerOptions options) {";
    private const string CALL_ARGUMENTS = "(options)";

    private readonly List<StringBuilder> _shards = [];
    private readonly Dictionary<string, int> _shardOf = new(StringComparer.Ordinal);
    private int _currentCost;

    /// <summary>Adds one type's factories, which call each other and nothing else in their shard.</summary>
    public void Add(string factories) {
      var cost = _estimatedMethods(factories);
      if (_shards.Count == 0 || _currentCost + cost > SHARD_METHOD_BUDGET) {
        _shards.Add(new StringBuilder());
        _currentCost = 0;
      }
      _shards[_shards.Count - 1].AppendLine(factories);
      _currentCost += cost;
      foreach (var entry in _declaredEntries(factories)) {
        _shardOf[entry] = _shards.Count - 1;
      }
    }

    /// <summary>
    /// Rewrites each call of a sharded factory in <paramref name="dispatch"/> to call it through its shard's field. A
    /// call of a factory the context keeps itself is left as it is.
    /// </summary>
    /// <remarks>
    /// A linear scan of the identifiers rather than a regular expression: the dispatch is as long as the type list, and
    /// only an identifier followed by <c>(options)</c> is looked up.
    /// </remarks>
    public string RouteCalls(string dispatch) {
      var routed = new StringBuilder(dispatch.Length);
      var copied = 0;
      var start = -1;
      for (var at = 0; at <= dispatch.Length; at++) {
        if (at < dispatch.Length && _isIdentifierChar(dispatch[at])) {
          if (start < 0) {
            start = at;
          }
          continue;
        }
        if (start >= 0) {
          if (string.CompareOrdinal(dispatch, at, CALL_ARGUMENTS, 0, CALL_ARGUMENTS.Length) == 0
              && _shardOf.TryGetValue(dispatch[start..at], out var shard)) {
            routed.Append(dispatch, copied, start - copied)
              .Append('(').Append(_fieldName(shard)).Append(" ??= new(this)).");
            copied = start;
          }
          start = -1;
        }
      }
      return routed.Append(dispatch, copied, dispatch.Length - copied).ToString();
    }

    /// <summary>The shard classes and the context's field for each.</summary>
    public string Render(Assembly assembly) {
      var shardSnippet = TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "JSON_METADATA_SHARD");
      var fieldSnippet = TemplateUtilities.ExtractSnippet(assembly, TEMPLATE_SNIPPET_FILE, "JSON_METADATA_SHARD_FIELD");
      var sb = new StringBuilder();
      for (var i = 0; i < _shards.Count; i++) {
        sb.AppendLine(fieldSnippet
            .Replace(PLACEHOLDER_SHARD_NAME, _className(i))
            .Replace(PLACEHOLDER_SHARD_FIELD, _fieldName(i)));
      }
      for (var i = 0; i < _shards.Count; i++) {
        sb.AppendLine();
        sb.AppendLine(shardSnippet
            .Replace(PLACEHOLDER_SHARD_NAME, _className(i))
            .Replace(PLACEHOLDER_SHARD_FACTORIES, TemplateUtilities.IndentCode(_shards[i].ToString().TrimEnd(), "  ")));
      }
      return sb.ToString();
    }

    /// <summary>The factories <paramref name="factories"/> declares for the context to call, by name.</summary>
    private static IEnumerable<string> _declaredEntries(string factories) {
      for (var at = factories.IndexOf(ENTRY_DECLARATION, StringComparison.Ordinal); at >= 0;
           at = factories.IndexOf(ENTRY_DECLARATION, at + ENTRY_DECLARATION.Length, StringComparison.Ordinal)) {
        var parameters = factories.IndexOf(ENTRY_PARAMETERS, at, StringComparison.Ordinal);
        var name = factories.LastIndexOf(' ', parameters) + 1;
        yield return factories[name..parameters];
      }
    }

    private static bool _isIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static string _className(int shard) => "JsonMetadataShard" + shard.ToString(CultureInfo.InvariantCulture);

    private static string _fieldName(int shard) => "_jsonMetadataShard" + shard.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// An upper bound on the methods <paramref name="factories"/> adds to a shard and its lambda class: one per lambda or
    /// expression body (<c>=&gt;</c>) and one per member declaration.
    /// </summary>
    private static int _estimatedMethods(string factories) =>
      _occurrences(factories, "=>") + _occurrences(factories, "private ") + _occurrences(factories, "internal ");

    private static int _occurrences(string text, string token) {
      var count = 0;
      for (var at = text.IndexOf(token, StringComparison.Ordinal); at >= 0; at = text.IndexOf(token, at + token.Length, StringComparison.Ordinal)) {
        count++;
      }
      return count;
    }
  }

  private const string PLACEHOLDER_SHARD_NAME = "__SHARD_NAME__";
  private const string PLACEHOLDER_SHARD_FIELD = "__SHARD_FIELD__";
  private const string PLACEHOLDER_SHARD_FACTORIES = "__SHARD_FACTORIES__";
}
