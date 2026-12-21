// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Hosting.AspNet;

namespace Whizbang.Hosting.AspNet.Tests;

/// <summary>
/// Tests for AddWhizbangAspNet service registration.
/// </summary>
public class ServiceCollectionExtensionsTests {

  [Test]
  public async Task AddWhizbangAspNet_RegistersStartupFilterAsync() {
    // Arrange
    var services = new ServiceCollection();

    // Act
    services.AddWhizbangAspNet();

    // Assert
    var descriptor = services.FirstOrDefault(d =>
      d.ServiceType == typeof(IStartupFilter) &&
      d.ImplementationType == typeof(WhizbangFlushStartupFilter));

    await Assert.That(descriptor).IsNotNull()
      .Because("AddWhizbangAspNet should register the startup filter");
    await Assert.That(descriptor!.Lifetime).IsEqualTo(ServiceLifetime.Singleton);
  }

  [Test]
  public async Task AddWhizbangAspNet_RegistersCorrelationStartupFilter_TurnkeyAsync() {
    // Arrange
    var services = new ServiceCollection();

    // Act
    services.AddWhizbangAspNet();

    // Assert — correlation capture is wired without any manual UseWhizbangCorrelation() call.
    var descriptor = services.FirstOrDefault(d =>
      d.ServiceType == typeof(IStartupFilter) &&
      d.ImplementationType == typeof(WhizbangCorrelationStartupFilter));

    await Assert.That(descriptor).IsNotNull()
      .Because("AddWhizbangAspNet should turnkey-register the correlation startup filter");
    await Assert.That(descriptor!.Lifetime).IsEqualTo(ServiceLifetime.Singleton);
  }

  [Test]
  public async Task AddWhizbangAspNet_RegistersSecurityHeadersStartupFilter_TurnkeyAsync() {
    // Arrange
    var services = new ServiceCollection();

    // Act
    services.AddWhizbangAspNet();

    // Assert — hardened response headers are wired without any manual UseWhizbangSecurityHeaders() call.
    var descriptor = services.FirstOrDefault(d =>
      d.ServiceType == typeof(IStartupFilter) &&
      d.ImplementationType == typeof(WhizbangSecurityHeadersStartupFilter));

    await Assert.That(descriptor).IsNotNull()
      .Because("AddWhizbangAspNet should turnkey-register the security-headers startup filter");
    await Assert.That(descriptor!.Lifetime).IsEqualTo(ServiceLifetime.Singleton);
  }

  [Test]
  public async Task AddWhizbangAspNet_CalledMultipleTimes_RegistersOnceAsync() {
    // Arrange
    var services = new ServiceCollection();

    // Act — call multiple times
    services.AddWhizbangAspNet();
    services.AddWhizbangAspNet();
    services.AddWhizbangAspNet();

    // Assert — only one registration (TryAddEnumerable prevents duplicates)
    var count = services.Count(d =>
      d.ServiceType == typeof(IStartupFilter) &&
      d.ImplementationType == typeof(WhizbangFlushStartupFilter));

    await Assert.That(count).IsEqualTo(1)
      .Because("TryAddEnumerable should prevent duplicate startup filter registrations");
  }

  [Test]
  public async Task AddWhizbangAspNet_ConfiguresHttpJsonOptions_WithCombinedWhizbangContextsAsync() {
    var services = new ServiceCollection();

    services.AddWhizbangAspNet();
    services.AddWhizbangAspNet();

    await using var provider = services.BuildServiceProvider();
    var jsonOptions = provider.GetRequiredService<IOptions<JsonOptions>>().Value;

    await Assert.That(jsonOptions.SerializerOptions.GetTypeInfo(typeof(MessageHop))).IsNotNull()
      .Because("AddWhizbangAspNet should prepend Whizbang's combined AOT TypeInfoResolver to HTTP JsonOptions");
  }
}
