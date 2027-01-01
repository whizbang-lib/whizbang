// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using HotChocolate;
using HotChocolate.Features;
using HotChocolate.Language;
using HotChocolate.Text.Json;
using HotChocolate.Types;
using Whizbang.Core;

namespace Whizbang.Transports.HotChocolate.Types;

/// <summary>
/// The GraphQL scalar of one <c>[WhizbangId]</c> type, named after it. On the wire it is a UUID string, the same
/// as the <c>UUID</c> scalar; on input it goes through the id's own <c>From(Guid)</c>, so a Guid the id refuses
/// (a version outside the id's <c>Versions</c>, UUIDv7 by default, or empty for an id declared with
/// <c>AcceptAnyVersion</c>) fails input coercion with a GraphQL error instead of reaching the resolver.
/// </summary>
/// <docs>apis/graphql/setup</docs>
/// <tests>tests/Whizbang.Transports.HotChocolate.Ids.Tests/Unit/WhizbangIdTypeTests.cs</tests>
internal sealed class WhizbangIdType : ScalarType {
  /// <summary>The error code of a value that is not a valid id.</summary>
  internal const string INVALID_ID_CODE = "WHIZBANG_INVALID_ID";

  private readonly Func<Guid, object> _fromGuid;

  /// <summary>Creates the scalar of an id type.</summary>
  /// <param name="idType">The <c>[WhizbangId]</c> struct type; its name is the scalar's name.</param>
  /// <param name="fromGuid">The id's <c>From(Guid)</c>, from <see cref="WhizbangIdProviderRegistry.GetGuidConversions"/>.</param>
  public WhizbangIdType(Type idType, Func<Guid, object> fromGuid)
      : base(TypeNameFormatter.SimpleName(idType), BindingBehavior.Implicit) {
    RuntimeType = idType;
    _fromGuid = fromGuid;
    Description = $"A {TypeNameFormatter.SimpleName(idType)}, written as a UUID string.";
#pragma warning disable S1075 // the URL of the UUID specification, published in the schema as @specifiedBy; not a host
    SpecifiedBy = "https://www.rfc-editor.org/rfc/rfc9562";
#pragma warning restore S1075
  }

  /// <inheritdoc />
  public override Type RuntimeType { get; }

  /// <inheritdoc />
  public override ScalarSerializationType SerializationType => ScalarSerializationType.String;

  /// <inheritdoc />
  public override object CoerceInputLiteral(IValueNode valueLiteral) => valueLiteral switch {
    StringValueNode text => _parse(text.Value),
    _ => throw _invalid($"The {Name} scalar takes a UUID string.")
  };

  /// <inheritdoc />
  public override object CoerceInputValue(JsonElement inputValue, IFeatureProvider context) =>
    inputValue.ValueKind == JsonValueKind.String
      ? _parse(inputValue.GetString()!)
      : throw _invalid($"The {Name} scalar takes a UUID string.");

  /// <inheritdoc />
  public override void CoerceOutputValue(object runtimeValue, ResultElement resultValue) =>
    resultValue.SetStringValue(_write(runtimeValue));

  /// <inheritdoc />
  public override IValueNode ValueToLiteral(object runtimeValue) => new StringValueNode(_write(runtimeValue));

  private string _write(object runtimeValue) => runtimeValue is IWhizbangId id && id.GetType() == RuntimeType
    ? id.ToGuid().ToString()
    : throw _invalid($"The {Name} scalar cannot write this value.");

  private object _parse(string text) {
    if (!Guid.TryParse(text, out var guid)) {
      throw _invalid($"The value is not a valid {Name}: it is not a UUID.");
    }
    try {
      return _fromGuid(guid);
    } catch (ArgumentException ex) {
      throw _invalid($"The value is not a valid {Name}: {ReasonOf(ex)}");
    }
  }

  /// <summary>
  /// The message of an id's <see cref="ArgumentException"/> without the " (Parameter 'value')" that .NET appends
  /// for its parameter name: that names a C# parameter, which means nothing to a GraphQL client.
  /// </summary>
  /// <param name="exception">The exception the id's <c>From(Guid)</c> threw.</param>
  /// <returns>The message, without the parameter suffix when it ends with one.</returns>
  internal static string ReasonOf(ArgumentException exception) {
    // The suffix as this runtime writes it, in its own language, rather than a copy of the English text.
    var suffix = new ArgumentException(string.Empty, exception.ParamName).Message;
    var message = exception.Message;
    return message.EndsWith(suffix, StringComparison.Ordinal) ? message[..^suffix.Length] : message;
  }

  private LeafCoercionException _invalid(string message) =>
    new(ErrorBuilder.New().SetMessage(message).SetCode(INVALID_ID_CODE).Build(), this);
}
