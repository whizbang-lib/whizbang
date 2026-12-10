// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Whizbang.Generators.Utilities;

namespace Whizbang.Generators;

/// <summary>
/// Subject-scoped data protection (#2850): the converter attached to each protected member of a command or event, and the
/// per-type registration of its subject id members, so the pipeline knows a message's keys before it serializes or reads
/// it. A member whose subject the analyzer could not resolve keeps its converter with subject index -1, so a write fails
/// instead of storing the value in plaintext.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#how-it-works</docs>
/// <tests>tests/Whizbang.Generators.Tests/ProtectedDataGeneratorTests.cs</tests>
public partial class MessageJsonContextGenerator {
  private const string DATA_PROTECTION_NAMESPACE = "global::Whizbang.Core.DataProtection";

  /// <summary>
  /// The statement that attaches the protected-member converter to the property at <paramref name="index"/>, or
  /// <see langword="null"/> when the property is not a protected member of <paramref name="message"/>.
  /// </summary>
  private static string? _protectedMemberConverterStatement(JsonMessageTypeInfo message, PropertyInfo prop, int index) {
    var member = message.Protection?.Members.FirstOrDefault(m => m.Name == prop.Name);
    if (member is null) {
      return null;
    }
    var at = index.ToString(CultureInfo.InvariantCulture);
    if (!message.Protection!.IsDocument) {
      return $"  properties[{at}].CustomConverter = "
        + $"new {DATA_PROTECTION_NAMESPACE}.ProtectedFieldConverter<{prop.Type}>({_protectedMemberLiteral(member)}, "
        + $"{METADATA_CLASS_CONTEXT}.GetOrCreateTypeInfo<{prop.Type}>(options));";
    }
    // #2918: a perspective model's member is stored by the document converter, and its getter names the model it is read
    // from, so the converter seals the value under that model's subject.
    return $"  properties[{at}].CustomConverter = "
      + $"new {DATA_PROTECTION_NAMESPACE}.ProtectedDocumentFieldConverter<{prop.Type}>({_protectedMemberLiteral(member)}, "
      + $"{METADATA_CLASS_CONTEXT}.GetOrCreateTypeInfo<{prop.Type}>(options));\n"
      + $"  properties[{at}].Get = {DATA_PROTECTION_NAMESPACE}.ProtectedDocuments.Owned(properties[{at}].Get!);";
  }

  /// <summary>Every protected command or event's registration, for the context's module initializer.</summary>
  private static string _generateProtectedTypeRegistrations(ImmutableArray<JsonMessageTypeInfo> messages) {
    var sb = new StringBuilder();
    foreach (var message in messages) {
      if (message.Protection is not { } protection) {
        continue;
      }
      var subjects = string.Join(", ", protection.Subjects.Select(s =>
        $"{DATA_PROTECTION_NAMESPACE}.ProtectedTypes.SubjectIdOf((({message.FullyQualifiedName})p).{s.Name})"));
      var names = string.Join(", ", protection.Subjects.Select(static s => $"\"{_stringLiteralContent(s.JsonName)}\""));
      var members = string.Join(", ", protection.Members.Select(_protectedMemberLiteral));
      // #2918: a perspective model registers as a document, whose members keep their projection storage and hashes.
      var register = protection.IsDocument ? "RegisterDocument" : "Register";
      // #2980: a document also names its subject id members, by which a physical field holding one is found.
      var memberNames = protection.IsDocument
        ? ", new string[] { " + string.Join(", ", protection.Subjects.Select(static s => $"\"{_stringLiteralContent(s.Name)}\"")) + " }"
        : "";
      sb.AppendLine($"    {DATA_PROTECTION_NAMESPACE}.ProtectedTypes.{register}(typeof({message.FullyQualifiedName}), "
        + $"static p => new global::System.Guid?[] {{ {subjects} }}, "
        + $"new string[] {{ {names} }}, "
        + $"new {DATA_PROTECTION_NAMESPACE}.ProtectedMember[] {{ {members} }}{memberNames});");
    }
    return sb.ToString();
  }

  private static string _protectedMemberLiteral(ProtectedMemberInfo member) =>
    $"new {DATA_PROTECTION_NAMESPACE}.ProtectedMember(\"{_stringLiteralContent(member.Name)}\", "
    + $"\"{_stringLiteralContent(member.DataClass)}\", "
    + (member.Purpose is null ? "null" : $"\"{_stringLiteralContent(member.Purpose)}\"")
    + $", {member.SubjectIndex.ToString(CultureInfo.InvariantCulture)})"
    + _initializer(member);

  // The declared storage, as the enum's member, and a hashed lookup; nothing for the service default and no lookup.
  private static string _initializer(ProtectedMemberInfo member) {
    var storage = member.Storage switch {
      1 => "Storage = global::Whizbang.Core.Attributes.ProtectedStorage.Plaintext",
      2 => "Storage = global::Whizbang.Core.Attributes.ProtectedStorage.Ciphertext",
      _ => null,
    };
    var indexed = member.Indexed ? "Indexed = true" : null;
    var parts = new[] { storage, indexed }.Where(static p => p is not null).ToArray();
    return parts.Length == 0 ? string.Empty : $" {{ {string.Join(", ", parts)} }}";
  }
}
