// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Whizbang.Core.Workers;

/// <summary>RED stub (#2913): registers the admission, binds and validates nothing.</summary>
public static class HeavyWorkServiceCollectionExtensions {
  /// <summary>RED stub.</summary>
  public static IServiceCollection AddWhizbangHeavyWorkAdmission(
      this IServiceCollection services, Func<IServiceProvider, IHeavyWorkAdmission> createAdmission) {
    services.AddOptions<HeavyWorkOptions>();
    services.TryAddSingleton(createAdmission);
    return services;
  }
}

/// <summary>RED stub (#2913): accepts every setting.</summary>
public sealed class HeavyWorkOptionsValidator : IValidateOptions<HeavyWorkOptions> {
  /// <inheritdoc />
  public ValidateOptionsResult Validate(string? name, HeavyWorkOptions options) => ValidateOptionsResult.Success;
}
