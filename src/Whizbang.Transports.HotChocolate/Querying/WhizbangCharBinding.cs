// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Whizbang.Transports.HotChocolate.Querying;

/// <summary>
/// Binds <c>char</c> to GraphQL's <c>String</c> unless the host bound it already (#3166). HotChocolate has no scalar for
/// <c>char</c>, so without a binding a schema with a <c>char</c> member is refused; a host that binds <c>char</c> itself
/// keeps its own binding.
/// </summary>
/// <remarks>
/// HotChocolate keeps runtime type bindings where they cannot be read, and refuses a second, different binding of the
/// same type by throwing <see cref="ArgumentException"/>. The binding runs after every other configuration of the
/// schema, so the host's comes first, and that refusal is how a host's binding is recognized.
/// </remarks>
/// <docs>apis/graphql/query-engines#char-members</docs>
/// <tests>tests/Whizbang.Transports.HotChocolate.Tests/Unit/WhizbangCharBindingTests.cs</tests>
public static partial class WhizbangCharBinding {
  /// <summary>Binds <c>char</c> to <c>String</c> unless it is bound already.</summary>
  /// <param name="schema">The schema builder.</param>
  /// <param name="services">The schema's services, for the logger.</param>
  /// <returns>True when Whizbang's binding was added; false when the host's is kept.</returns>
  public static bool TryBind(ISchemaBuilder schema, IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(schema);
    ArgumentNullException.ThrowIfNull(services);
    try {
      schema.BindRuntimeType<char, StringType>();
      return true;
    } catch (ArgumentException ex) {
      var logger = services.GetService<ILoggerFactory>()?.CreateLogger(Whizbang.Core.TypeNameFormatter.DisplayName(typeof(WhizbangCharBinding)))
        ?? NullLogger.Instance;
      HostBindingKept(logger, ex.Message);
      return false;
    }
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "The schema binds char already, so Whizbang's binding of char to String is not added: {Reason}")]
  private static partial void HostBindingKept(ILogger logger, string reason);
}
