// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate;
using HotChocolate.Execution.Configuration;
using HotChocolate.Language;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

// HotChocolate's source generator writes the resolvers of this assembly's [QueryType] classes (#3142). Each class is
// added on its own by the registration that publishes it (AddWhizbangStartupStatus, AddWhizbangApplyStacks), never all
// at once, so the generator is told to write no module that would add them together: with types left out of the
// module and no DataLoaders, it writes none, and no public method is generated into this assembly.
[assembly: Module("WhizbangTransportsHotChocolate", ModuleOptions.RegisterDataLoader)]

namespace Whizbang.Transports.HotChocolate;

/// <summary>
/// Adds the fields of one class HotChocolate's source generator wrote to the query type, the way the generator's own
/// module registration does: the generated configuration is applied to the type named <c>Query</c>, and a query type
/// is added when the host has none.
/// </summary>
/// <tests>tests/Whizbang.Transports.HotChocolate.Tests/Unit/StartupStatusQueryTests.cs</tests>
/// <tests>tests/Whizbang.Transports.HotChocolate.Tests/Unit/ApplyStackQueryTests.cs</tests>
internal static class GeneratedQueryFields {
  /// <summary>Adds the fields <paramref name="initialize"/> declares to the query type.</summary>
  /// <param name="builder">The HotChocolate request executor builder.</param>
  /// <param name="name">The generated class's name; the key that keeps a second call from adding its fields twice.</param>
  /// <param name="initialize">The class's generated <c>Initialize</c>.</param>
  /// <returns>The builder for chaining.</returns>
  internal static IRequestExecutorBuilder Add(
      IRequestExecutorBuilder builder,
      string name,
      Action<IObjectTypeDescriptor> initialize) {
    var key = $"Whizbang.Transports.HotChocolate::{name}";
    builder.ConfigureDescriptorContext(context =>
      context.TypeConfiguration.TryAdd(key, OperationTypeNames.Query, () => initialize));
    return builder.ConfigureSchema(schema => schema.TryAddRootType(
      () => new ObjectType(descriptor => descriptor.Name(OperationTypeNames.Query)),
      OperationType.Query));
  }
}
