// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Whizbang.Core.Workers;

/// <summary>Registers the server-wide admission of heavy work (#2913) a driver builds.</summary>
/// <docs>operations/infrastructure/storage-maintenance#server-wide-admission-of-heavy-work</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HeavyWorkOptionsTests.cs</tests>
public static class HeavyWorkServiceCollectionExtensions {
  /// <summary>
  /// Registers <see cref="HeavyWorkOptions"/>, bound from <c>Whizbang:HeavyWork</c> and validated at start, and the
  /// driver's admission. Idempotent: an admission the host registered first is kept.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <param name="createAdmission">Builds the driver's admission from the container.</param>
  /// <returns>The service collection, for chaining.</returns>
  public static IServiceCollection AddWhizbangHeavyWorkAdmission(
      this IServiceCollection services, Func<IServiceProvider, IHeavyWorkAdmission> createAdmission) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(createAdmission);

    services.AddOptions<HeavyWorkOptions>().ValidateOnStart();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<HeavyWorkOptions>, ConfigureOptions<HeavyWorkOptions>>(sp => {
      var configuration = sp.GetService<IConfiguration>();
      return new ConfigureOptions<HeavyWorkOptions>(options => {
        if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
          configuration.GetSection(HeavyWorkOptions.SECTION).Bind(options);
#pragma warning restore IL2026
        }
      });
    }));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<HeavyWorkOptions>, HeavyWorkOptionsValidator>(
      _ => new HeavyWorkOptionsValidator()));
    services.TryAddSingleton(createAdmission);
    return services;
  }
}

/// <summary>Refuses heavy-work settings no admission could honor, naming each key (#2913).</summary>
/// <docs>operations/infrastructure/storage-maintenance#server-wide-admission-of-heavy-work</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HeavyWorkOptionsTests.cs</tests>
public sealed class HeavyWorkOptionsValidator : IValidateOptions<HeavyWorkOptions> {
  /// <inheritdoc />
  public ValidateOptionsResult Validate(string? name, HeavyWorkOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    var failures = new List<string>();
    if (options.MaxConcurrent < 1) {
      failures.Add(_failure(nameof(options.MaxConcurrent), "must be at least 1", options.MaxConcurrent));
    }
    if (!(options.MaxBackendShare > 0 && options.MaxBackendShare <= 1)) {
      failures.Add(_failure(nameof(options.MaxBackendShare), "must be greater than 0 and at most 1", options.MaxBackendShare));
    }
    if (options.RetryDelay <= TimeSpan.Zero) {
      failures.Add(_failure(nameof(options.RetryDelay), "must be greater than zero", options.RetryDelay));
    }
    if (options.StartupDeferralPasses < 0) {
      failures.Add(_failure(nameof(options.StartupDeferralPasses), "must not be negative; 0 runs heavy steps from the first pass",
        options.StartupDeferralPasses));
    }
    if (options.MaxWait < TimeSpan.Zero) {
      failures.Add(_failure(nameof(options.MaxWait), "must not be negative; 00:00:00 asks once", options.MaxWait));
    }
    return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
  }

  private static string _failure(string key, string rule, object value) =>
    string.Create(CultureInfo.InvariantCulture, $"{HeavyWorkOptions.SECTION}:{key} {rule}; it is {value}.");
}
