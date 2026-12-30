// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate.Language;

namespace Whizbang.Transports.HotChocolate.Postgres.Integration.Tests.Baseline;

/// <summary>
/// A schema as the pins compare it (#3166): parsed, every description removed, and printed again. HotChocolate reads
/// descriptions from the XML documentation beside the assemblies, which one build writes and another does not, and a
/// description changes how the printer wraps a field's arguments; neither is the schema's shape. Parsing, not text
/// matching, so a description holding quotes, a block string or anything else is removed whole.
/// </summary>
public static class PinnedSchema {
  /// <summary>The schema printed without descriptions, ending in a line break.</summary>
  public static string Normalize(string sdl) {
    var document = Utf8GraphQLParser.Parse(sdl);
    return new DocumentNode([.. document.Definitions.Select(_withoutDescriptions)]).ToString().Trim() + "\n";
  }

  /// <summary>
  /// Each type, each of its fields with its type, each field's argument with its type, and each enumeration value, one
  /// string each: what a client can name.
  /// </summary>
  public static HashSet<string> Members(string sdl) {
    var members = new HashSet<string>(StringComparer.Ordinal);
    foreach (var definition in Utf8GraphQLParser.Parse(sdl).Definitions) {
      switch (definition) {
        case ObjectTypeDefinitionNode type:
          _fields(members, type.Name.Value, type.Fields);
          break;
        case InterfaceTypeDefinitionNode type:
          _fields(members, type.Name.Value, type.Fields);
          break;
        case InputObjectTypeDefinitionNode type:
          members.Add(type.Name.Value);
          foreach (var field in type.Fields) {
            members.Add($"{type.Name.Value}.{field.Name.Value}: {field.Type.ToString()}");
          }
          break;
        case EnumTypeDefinitionNode type:
          members.Add(type.Name.Value);
          foreach (var value in type.Values) {
            members.Add($"{type.Name.Value}.{value.Name.Value}");
          }
          break;
        case INamedSyntaxNode named:
          members.Add(named.Name.Value);
          break;
        default:
          break;
      }
    }
    return members;
  }

  private static void _fields(HashSet<string> members, string type, IReadOnlyList<FieldDefinitionNode> fields) {
    members.Add(type);
    foreach (var field in fields) {
      members.Add($"{type}.{field.Name.Value}: {field.Type.ToString()}");
      foreach (var argument in field.Arguments) {
        members.Add($"{type}.{field.Name.Value}({argument.Name.Value}: {argument.Type.ToString()})");
      }
    }
  }

  private static IDefinitionNode _withoutDescriptions(IDefinitionNode definition) => definition switch {
    ObjectTypeDefinitionNode type => type.WithDescription(null).WithFields([.. type.Fields.Select(_field)]),
    InterfaceTypeDefinitionNode type => type.WithDescription(null).WithFields([.. type.Fields.Select(_field)]),
    InputObjectTypeDefinitionNode type => type.WithDescription(null).WithFields([.. type.Fields.Select(f => f.WithDescription(null))]),
    EnumTypeDefinitionNode type => type.WithDescription(null).WithValues([.. type.Values.Select(v => v.WithDescription(null))]),
    ScalarTypeDefinitionNode type => type.WithDescription(null),
    UnionTypeDefinitionNode type => type.WithDescription(null),
    DirectiveDefinitionNode directive => directive.WithDescription(null).WithArguments([.. directive.Arguments.Select(a => a.WithDescription(null))]),
    _ => definition,
  };

  private static FieldDefinitionNode _field(FieldDefinitionNode field) =>
    field.WithDescription(null).WithArguments([.. field.Arguments.Select(a => a.WithDescription(null))]);
}
