// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Whizbang.Core;
using Whizbang.Core.Lenses;

namespace Whizbang.Data.EFCore.Postgres.Perspectives;

/// <summary>
/// One member of a perspective document that Entity Framework and the atomic upsert's serializer store under different
/// keys (#3139).
/// </summary>
/// <param name="RowType">The perspective row the document belongs to.</param>
/// <param name="Column">The jsonb column the document lives in.</param>
/// <param name="MemberPath">The member's C# path from the document's root, such as <c>Inner.Town</c>.</param>
/// <param name="DeclaringType">The type that declares the member.</param>
/// <param name="ModelParentPath">
/// The keys from the column's root to the object holding the member, as Entity Framework names them, with
/// <see cref="TemporalPath.COLLECTION"/> for every element of a collection.
/// </param>
/// <param name="ModelKey">The key Entity Framework reads, queries and writes.</param>
/// <param name="SerializerKey">The key the atomic upsert writes.</param>
/// <docs>fundamentals/perspectives/document-keys</docs>
public sealed record DocumentKeyMismatch(
    Type RowType,
    string Column,
    string MemberPath,
    Type DeclaringType,
    ImmutableArray<string> ModelParentPath,
    string ModelKey,
    string SerializerKey) {
  private static string _rowName(Type rowType) =>
    rowType.IsGenericType
      ? $"PerspectiveRow<{TypeNameFormatter.SimpleName(rowType.GetGenericArguments()[0])}>"
      : TypeNameFormatter.SimpleName(rowType);

  /// <summary>Whether the two keys are the same, so the member is not a mismatch at all.</summary>
  internal bool Agrees => string.Equals(ModelKey, SerializerKey, StringComparison.Ordinal);

  /// <summary>The mismatch as one line: the row, the column, the member, its type and both keys.</summary>
  public override string ToString() =>
    $"{_rowName(RowType)}, column {Column}: {MemberPath} (on {TypeNameFormatter.SimpleName(DeclaringType)}) "
    + $"is '{ModelKey}' to Entity Framework and '{SerializerKey}' to the serializer";
}

/// <summary>
/// Thrown when a perspective document's two writers would store a member under different keys and the model opted out of
/// aligning them with <see cref="DocumentKeyAlignment.Refuse"/>, or when a member cannot be aligned (#3139).
/// </summary>
/// <docs>fundamentals/perspectives/document-keys</docs>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
  Justification = "Always raised with the members that disagree; a message-only or empty exception would name none.")]
public sealed class DocumentKeyMismatchException : InvalidOperationException {
  /// <summary>Creates the exception for the members whose keys disagree.</summary>
  /// <param name="mismatches">The members.</param>
  public DocumentKeyMismatchException(IReadOnlyList<DocumentKeyMismatch> mismatches) : this(mismatches, unalignable: false) { }

  /// <summary>Creates the exception for members whose keys disagree, or that an aligned model cannot align.</summary>
  /// <param name="mismatches">The members.</param>
  /// <param name="unalignable">True when the model is aligned and these members defeat it.</param>
  internal DocumentKeyMismatchException(IReadOnlyList<DocumentKeyMismatch> mismatches, bool unalignable)
      : base(_message(mismatches ?? throw new ArgumentNullException(nameof(mismatches)), unalignable)) =>
    Mismatches = mismatches;

  /// <summary>The members whose keys disagree.</summary>
  public IReadOnlyList<DocumentKeyMismatch> Mismatches { get; }

  private static string _message(IReadOnlyList<DocumentKeyMismatch> mismatches, bool unalignable) {
    var sb = new StringBuilder();
    if (unalignable) {
      sb.Append("The model is aligned with DocumentKeyAlignment.AlignWithModel (the default), but these perspective document members cannot be ")
        .Append("aligned: the serializer has one name per member of a type, and the model gives one member two names, or ")
        .Append("gives two members of one type the same name. ").Append(mismatches.Count).Append(" member(s):");
    } else {
      sb.Append("A perspective document member is stored under one key by Entity Framework (reads, containment queries, ")
        .Append("tracked saves) and under another by the atomic upsert (the serializer), so a value one writes the other ")
        .Append("never finds, and the model opts out of aligning them with DocumentKeyAlignment.Refuse. ")
        .Append(mismatches.Count).Append(" member(s) disagree:");
    }
    foreach (var mismatch in mismatches) {
      sb.Append("\n  - ").Append(mismatch);
    }
    sb.Append("\nGive each member one name for both: configure HasJsonPropertyName with the serializer's key, or change ")
      .Append("the member's [JsonPropertyName]");
    if (!unalignable) {
      sb.Append(", or stop opting out: without modelBuilder.UseWhizbangDocumentKeyAlignment(DocumentKeyAlignment.Refuse) ")
        .Append("the atomic upsert writes Entity Framework's keys");
    }
    sb.Append(". See fundamentals/perspectives/document-keys.");
    return sb.ToString();
  }
}

/// <summary>
/// Compares the keys Entity Framework's model gives a perspective document's members with the keys the atomic upsert's
/// serializer writes them under (#3139).
/// </summary>
/// <remarks>
/// <para>
/// A perspective document stored with <c>ComplexProperty().ToJson()</c> has two writers. Entity Framework reads it,
/// translates containment queries against it and writes it on a tracked save, all under the names in its model:
/// <c>HasJsonPropertyName</c>, and <c>[JsonPropertyName]</c> on a scalar. It has no attribute convention for a complex
/// property; the one <see cref="DocumentKeyAgreementConventionSetPlugin"/> adds through the Whizbang options extension
/// gives a nested object or collection its <c>[JsonPropertyName]</c>. The atomic upsert serializes the model with the
/// persistence profile, which honors <c>[JsonPropertyName]</c> everywhere and never sees a fluent rename, so what is left
/// to disagree is a fluent rename, or an attribute in a context configured without the extension.
/// </para>
/// <para>
/// The serializer's key for a member is read from its metadata. Metadata that names the member it came from (an attribute
/// provider) is matched exactly; the framework's generated contexts build theirs without one and write a member under
/// its <c>[JsonPropertyName]</c> or its own name, so a property of either name is the member's. A type the serializer
/// cannot describe as an object is not judged: the atomic upsert declines such a model and Entity Framework writes it.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/document-keys</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/DocumentKeyAgreementTests.cs</tests>
public static class DocumentKeyAgreement {
  /// <summary>Every member of every perspective document in the model whose two keys differ, by column and path.</summary>
  /// <param name="model">The context's model.</param>
  /// <param name="options">The options the atomic upsert serializes documents with.</param>
  /// <returns>The mismatches, ordered by row, column and member path.</returns>
  public static IReadOnlyList<DocumentKeyMismatch> MismatchesOf(IReadOnlyModel model, JsonSerializerOptions options) {
    ArgumentNullException.ThrowIfNull(model);
    ArgumentNullException.ThrowIfNull(options);

    return [.. _pairsOf(model, options).Where(static p => !p.Agrees)];
  }

  /// <summary>
  /// The options the atomic upsert, and every other path that reads or writes a perspective document with the
  /// serializer, uses for this model's documents.
  /// </summary>
  /// <param name="model">The context's model.</param>
  /// <returns>
  /// <see cref="PerspectiveDocumentSerialization.Options"/> itself when both writers agree on every key; otherwise
  /// options whose metadata is renamed to the model's keys, unless the model opted out with
  /// <see cref="DocumentKeyAlignment.Refuse"/>.
  /// </returns>
  /// <exception cref="DocumentKeyMismatchException">
  /// The writers disagree and the model opted out of alignment, or a member cannot be aligned.
  /// </exception>
  /// <remarks>
  /// <para>
  /// Built once per model and reused until the persistence profile is rebuilt (an assembly registering its contexts
  /// late): a write pays a table lookup and a reference comparison, never the walk. The aligned options are a copy of the
  /// profile's with one more metadata modifier, which renames a property when the serializer first describes its type;
  /// nothing per write, and the profile itself, every other model's documents and the SQL are untouched.
  /// </para>
  /// <para>
  /// A refusal is remembered too and rethrown on every call, so a context that cannot be written never writes.
  /// </para>
  /// </remarks>
  public static JsonSerializerOptions DocumentOptionsFor(IReadOnlyModel model) {
    ArgumentNullException.ThrowIfNull(model);

    var profile = PerspectiveDocumentSerialization.Options;
    if (!_byModel.TryGetValue(model, out var resolved) || !ReferenceEquals(resolved.Profile, profile)) {
      resolved = _resolve(model, profile);
      _byModel.AddOrUpdate(model, resolved);
    }
    return resolved.Options ?? throw new DocumentKeyMismatchException(resolved.Refused, resolved.Unalignable);
  }

  private static readonly ConditionalWeakTable<IReadOnlyModel, Resolved> _byModel = [];

  private sealed record Resolved(
    JsonSerializerOptions Profile, JsonSerializerOptions? Options, IReadOnlyList<DocumentKeyMismatch> Refused, bool Unalignable);

  private static Resolved _resolve(IReadOnlyModel model, JsonSerializerOptions profile) {
    var pairs = _pairsOf(model, profile);
    var mismatches = pairs.Where(static p => !p.Agrees).ToList();
    if (mismatches.Count == 0) {
      return new Resolved(profile, profile, [], Unalignable: false);
    }
    if (DocumentKeyAlignmentModelExtensions.AlignmentOf(model) == DocumentKeyAlignment.Refuse) {
      return new Resolved(profile, null, mismatches, Unalignable: false);
    }

    var unalignable = _unalignable(pairs, profile);
    return unalignable.Count > 0
      ? new Resolved(profile, null, unalignable, Unalignable: true)
      : new Resolved(profile, _aligned(profile, mismatches), [], Unalignable: false);
  }

  /// <summary>
  /// The members alignment cannot serve: one member of a type the model names two ways (the serializer has one name per
  /// member of a type), and members of one type that would end on the same key.
  /// </summary>
  private static List<DocumentKeyMismatch> _unalignable(List<DocumentKeyMismatch> pairs, JsonSerializerOptions profile) {
    var found = pairs.GroupBy(static p => (p.DeclaringType, p.SerializerKey))
      .Where(static member => member.Select(static p => p.ModelKey).Distinct(StringComparer.Ordinal).Skip(1).Any())
      .SelectMany(static member => member)
      .ToList();

    foreach (var type in pairs.Where(static p => !p.Agrees).GroupBy(static p => p.DeclaringType)) {
      var renames = type.GroupBy(static p => p.SerializerKey, StringComparer.Ordinal)
        .ToDictionary(static g => g.Key, static g => g.First().ModelKey, StringComparer.Ordinal);
      var keys = profile.GetTypeInfo(type.Key).Properties
        .Select(p => renames.TryGetValue(p.Name, out var key) ? key : p.Name);
      var repeated = keys.GroupBy(static k => k, StringComparer.Ordinal).Where(static g => g.Skip(1).Any())
        .Select(static g => g.Key).ToHashSet(StringComparer.Ordinal);
      found.AddRange(type.Where(p => repeated.Contains(p.ModelKey)));
    }

    return [.. found.Distinct()
      .OrderBy(static m => m.MemberPath, StringComparer.Ordinal)];
  }

  /// <summary>The profile's options with one more modifier: each mismatched property renamed to the model's key.</summary>
  private static JsonSerializerOptions _aligned(JsonSerializerOptions profile, List<DocumentKeyMismatch> mismatches) {
    var renames = mismatches
      .GroupBy(static m => m.DeclaringType)
      .ToFrozenDictionary(
        static type => type.Key,
        static type => type.GroupBy(static m => m.SerializerKey, StringComparer.Ordinal)
          .ToFrozenDictionary(static g => g.Key, static g => g.First().ModelKey, StringComparer.Ordinal));

    var aligned = new JsonSerializerOptions(profile) {
      TypeInfoResolver = profile.TypeInfoResolver!.WithAddedModifier(info => {
        if (renames.TryGetValue(info.Type, out var keys)) {
          // Indexed rather than foreach: the list is an interface, whose enumerator would be allocated on every
          // resolution of the type, and the atomic upsert resolves its document's root type on every write.
          var properties = info.Properties;
          for (var i = 0; i < properties.Count; i++) {
            if (keys.TryGetValue(properties[i].Name, out var key)) {
              properties[i].Name = key;
            }
          }
        }
      }),
    };
    aligned.MakeReadOnly();
    return aligned;
  }

  /// <summary>Every mapped member of every perspective document with both of its keys, agreeing or not.</summary>
  private static List<DocumentKeyMismatch> _pairsOf(IReadOnlyModel model, JsonSerializerOptions options) {
    var found = new List<DocumentKeyMismatch>();
    foreach (var entityType in model.GetEntityTypes()) {
      // A row whose model the serializer cannot describe is never written by the atomic upsert (it declines, and Entity
      // Framework writes the whole row), so its keys have one writer.
      if (!entityType.ClrType.IsGenericType || entityType.ClrType.GetGenericTypeDefinition() != typeof(PerspectiveRow<>)
          || !options.TryGetTypeInfo(entityType.ClrType.GetGenericArguments()[0], out _)) {
        continue;
      }
      foreach (var root in entityType.GetComplexProperties()) {
        if (root.ComplexType.GetContainerColumnName() is { } column) {
          var parent = root.IsCollection ? ImmutableArray.Create(TemporalPath.COLLECTION) : [];
          _walk(new Walk(entityType.ClrType, column, options, found), root.ComplexType, parent, string.Empty);
        }
      }
    }

    return [.. found
      .OrderBy(m => TypeNameFormatter.SimpleName(m.RowType), StringComparer.Ordinal)
      .ThenBy(m => m.Column, StringComparer.Ordinal)
      .ThenBy(m => m.MemberPath, StringComparer.Ordinal)];
  }

  private sealed record Walk(Type RowType, string Column, JsonSerializerOptions Options, List<DocumentKeyMismatch> Found);

  private static void _walk(Walk walk, IReadOnlyComplexType type, ImmutableArray<string> parent, string path) {
    if (!walk.Options.TryGetTypeInfo(type.ClrType, out var info) || info.Kind != JsonTypeInfoKind.Object) {
      return;
    }

    foreach (var property in type.GetProperties().Where(static p => !p.IsShadowProperty())) {
      _compare(walk, info, type.ClrType, parent, path, property, ModelKeyOf(property));
    }

    foreach (var complex in type.GetComplexProperties()) {
      var modelKey = ModelKeyOf(complex);
      _compare(walk, info, type.ClrType, parent, path, complex, modelKey);
      var below = parent.Add(modelKey);
      if (complex.IsCollection) {
        below = below.Add(TemporalPath.COLLECTION);
      }
      _walk(walk, complex.ComplexType, below, _join(path, complex.Name));
    }
  }

  private static void _compare(
      Walk walk, JsonTypeInfo info, Type declaringType, ImmutableArray<string> parent, string path,
      IReadOnlyPropertyBase member, string modelKey) {
    // A member mapped from a field has no property; its key is then matched by its own name.
    if (SerializerKeyOf(info, member.PropertyInfo, member.Name) is { } serializerKey) {
      walk.Found.Add(new DocumentKeyMismatch(
        walk.RowType, walk.Column, _join(path, member.Name), declaringType, parent, modelKey, serializerKey));
    }
  }

  /// <summary>
  /// The key the serializer writes a member under, from its metadata for the declaring type, or null when the metadata
  /// lists no property for the member.
  /// </summary>
  /// <param name="info">The serializer's metadata for the declaring type.</param>
  /// <param name="member">The member, when Entity Framework knows it.</param>
  /// <param name="name">The member's C# name.</param>
  /// <returns>The key, or null.</returns>
  internal static string? SerializerKeyOf(JsonTypeInfo info, MemberInfo? member, string name) {
    string? declared = null;
    foreach (var property in info.Properties) {
      if (property.AttributeProvider is MemberInfo provider) {
        if (string.Equals(provider.Name, name, StringComparison.Ordinal)) {
          return property.Name;
        }
        continue;
      }
      // Metadata built without an attribute provider: the member's own name, or its declared one.
      declared ??= member?.GetCustomAttribute<JsonPropertyNameAttribute>(inherit: false)?.Name ?? name;
      if (string.Equals(property.Name, declared, StringComparison.Ordinal)) {
        return property.Name;
      }
    }
    return null;
  }

  private static string _join(string path, string name) => path.Length == 0 ? name : path + "." + name;

  /// <summary>The key Entity Framework reads, queries and writes a member under: its JSON name, or else its own name.</summary>
  /// <param name="member">A scalar or complex property.</param>
  /// <returns>The key.</returns>
  /// <remarks>
  /// Every walk here visits JSON-mapped types, where Entity Framework always returns a name (the member's own when nothing
  /// renames it), so the fallback is the contract for a member outside any JSON document; it is asserted directly by the
  /// tests rather than through a walk that never reaches it.
  /// </remarks>
  /// <docs>fundamentals/perspectives/document-keys</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/DocumentKeyAgreementTests.cs:ModelKeyOf_AMemberOutsideAnyJsonDocument_IsItsOwnNameAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/DocumentKeyAgreementTests.cs:ModelKeyOf_AMemberRenamedInItsDocument_IsTheModelsKeyAsync</tests>
  internal static string ModelKeyOf(IReadOnlyPropertyBase member) {
    // Entity Framework answers for a scalar and for a complex property through separate extensions.
    var jsonName = member switch {
      IReadOnlyProperty property => property.GetJsonPropertyName(),
      _ => ((IReadOnlyComplexProperty)member).GetJsonPropertyName(),
    };
    return jsonName ?? member.Name;
  }

  /// <summary>
  /// Every nested member of every perspective document the options extension's convention renamed to its
  /// <c>[JsonPropertyName]</c>, with the C# name Entity Framework stored it under before (#3139). A member the context
  /// named itself with <c>HasJsonPropertyName</c> is not one: Entity Framework always wrote that name.
  /// </summary>
  /// <param name="model">The context's model.</param>
  /// <returns>The renames, with the row, the column, the model keys of the parents and the member's C# path.</returns>
  internal static List<AttributeRename> AttributeRenamesOf(IReadOnlyModel model) {
    var found = new List<AttributeRename>();
    // A perspective row's documents (its data, metadata and scope) are objects, never collections.
    var documents = model.GetEntityTypes()
      .Where(static e => DeclaredKeyShapes.IsPerspectiveRow(e.ClrType))
      .SelectMany(static e => e.GetComplexProperties().Select(root => (Row: e.ClrType, Document: root.ComplexType)))
      .Where(static d => d.Document.GetContainerColumnName() is not null);
    foreach (var (row, document) in documents) {
      _renames(row, document.GetContainerColumnName()!, document, [], string.Empty, found);
    }
    return found;
  }

  private static void _renames(
      Type rowType, string column, IReadOnlyComplexType type, ImmutableArray<string> parent, string path, List<AttributeRename> found) {
    foreach (var complex in type.GetComplexProperties()) {
      var modelKey = ModelKeyOf(complex);
      var memberPath = _join(path, complex.Name);
      // An attribute naming the member by its own C# name moves nothing: a row holding both keys is left whole.
      if (complex.FindAnnotation(DocumentKeyAgreementConventionSetPlugin.RENAMED_FROM_ANNOTATION) is { } renamedFrom) {
        found.Add(new AttributeRename(rowType, column, parent, memberPath, (string)renamedFrom.Value!, modelKey));
      }
      var below = parent.Add(modelKey);
      if (complex.IsCollection) {
        below = below.Add(TemporalPath.COLLECTION);
      }
      _renames(rowType, column, complex.ComplexType, below, memberPath, found);
    }
  }
}

/// <summary>A nested member the convention renamed to its <c>[JsonPropertyName]</c>, and the C# name it was stored under.</summary>
/// <param name="RowType">The perspective row the document belongs to.</param>
/// <param name="Column">The jsonb column the document lives in.</param>
/// <param name="ModelParentPath">The model keys from the column's root to the object holding the member.</param>
/// <param name="MemberPath">The member's C# path from the document's root.</param>
/// <param name="OldKey">The C# name Entity Framework stored it under before the convention.</param>
/// <param name="NewKey">The attribute's name, the key the model reads.</param>
internal sealed record AttributeRename(
    Type RowType, string Column, ImmutableArray<string> ModelParentPath, string MemberPath, string OldKey, string NewKey);
