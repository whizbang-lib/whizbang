// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate.Types;

namespace Whizbang.Transports.HotChocolate.Types;

/// <summary>
/// The GraphQL enum of <typeparamref name="TEnum"/>, with every value declared here rather than read by
/// HotChocolate. Bound implicitly, HotChocolate reads the values with <c>Enum.GetValues(Type)</c> and builds the type
/// with <c>MakeGenericType</c>, and native AOT has code for neither (#3142); constructed and registered as an
/// instance, with the values from the generic <see cref="Enum.GetValues{TEnum}()"/>, it needs neither.
/// </summary>
/// <typeparam name="TEnum">The enum.</typeparam>
/// <tests>tests/Whizbang.Transports.HotChocolate.Tests/Unit/StartupStatusQueryTests.cs</tests>
internal sealed class DeclaredEnumType<TEnum> : EnumType<TEnum> where TEnum : struct, Enum {
  /// <inheritdoc />
  protected override void Configure(IEnumTypeDescriptor<TEnum> descriptor) {
    descriptor.BindValuesExplicitly();
    foreach (var value in Enum.GetValues<TEnum>()) {
      descriptor.Value(value);
    }
  }
}
