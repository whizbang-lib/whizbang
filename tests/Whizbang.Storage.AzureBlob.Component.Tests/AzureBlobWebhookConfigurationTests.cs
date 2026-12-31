// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Storage.AzureBlob.Tests;

/// <summary>
/// #3241: the webhook source is configured with who may post to it, by Microsoft Entra token or by shared secret, and the
/// service does not start with neither, with both, with half of one, or with no endpoint mapped. The secret is never shown.
/// </summary>
/// <code-under-test>src/Whizbang.Storage.AzureBlob/Changes/AzureBlobWebhookOptions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Storage.AzureBlob/Changes/AzureBlobWebhookEndpointCheck.cs</code-under-test>
/// <code-under-test>src/Whizbang.Storage.AzureBlob/AzureBlobStorageConfiguration.cs</code-under-test>
/// <docs>fundamentals/storage/azure-blob-change-events#who-may-post</docs>
public class AzureBlobWebhookConfigurationTests {
  private const string SECTION = "Whizbang:Storage:AzureBlob:Changes:Webhook:";
  private const string TENANT = "11111111-1111-1111-1111-111111111111";
  private const string SECRET = "0123456789abcdef0123456789abcdef";

  private static HostApplicationBuilder _builder(params (string Key, string Value)[] webhook) {
    var builder = Host.CreateEmptyApplicationBuilder(null);
    builder.Configuration.AddInMemoryCollection([
      new("Whizbang:Storage:AzureBlob:ConnectionString", "UseDevelopmentStorage=true"),
      new("Whizbang:Storage:AzureBlob:Changes:Source", "EventGridWebhook"),
      .. webhook.Select(static v => new KeyValuePair<string, string?>(SECTION + v.Key, v.Value))]);
    builder.Services.AddWhizbangAzureBlobStorage();
    return builder;
  }

  [Test]
  public async Task TheEntraSettings_AreBound_AndCheckTheCallersOfTheSourceAsync() {
    using var host = _builder(("TenantId", TENANT), ("Audience", " api://storage-events "), ("AllowedApplicationId", "app-1"),
      ("Authority", "https://login.microsoftonline.us")).Build();

    var webhook = host.Services.GetRequiredService<IOptions<AzureBlobStorageOptions>>().Value.Changes!.Webhook;
    var source = StorageChangeSourceSelection.Resolve(host.Services).Single();
    var answer = await host.Services.GetRequiredService<StorageChangeWebhooks>().HandleAsync(
      new StorageChangeWebhookRequest("POST", static _ => null, Stream.Null), default);

    await Assert.That(webhook.TenantId).IsEqualTo(TENANT);
    await Assert.That(webhook.Audience).IsEqualTo("api://storage-events");
    await Assert.That(webhook.AllowedApplicationId).IsEqualTo("app-1");
    await Assert.That(webhook.Authority).IsEqualTo(new Uri("https://login.microsoftonline.us"));
    await Assert.That(source.Name).IsEqualTo("azure-blob:devstoreaccount1:event-grid-webhook");
    await Assert.That(answer.StatusCode).IsEqualTo(401);
  }

  [Test]
  public async Task TheSharedSecrets_AreBound_LetTheirCallerIn_AndAreNeverShownAsync() {
    var previous = SECRET + "-previous";
    using var host = _builder(("SharedSecret", SECRET), ("PreviousSharedSecret", previous)).Build();
    var webhook = host.Services.GetRequiredService<IOptions<AzureBlobStorageOptions>>().Value.Changes!.Webhook;
    var webhooks = host.Services.GetRequiredService<StorageChangeWebhooks>();

    foreach (var secret in new[] { SECRET, previous }) {
      await using var body = new MemoryStream(Encoding.UTF8.GetBytes("[]"));
      var answer = await webhooks.HandleAsync(
        new StorageChangeWebhookRequest("POST", name => name == "Authorization" ? "Bearer " + secret : null, body), default);
      await Assert.That(answer.StatusCode).IsEqualTo(200);
    }
    await Assert.That($"{webhook.SharedSecret} {webhook.PreviousSharedSecret}").DoesNotContain("0123456789");
    await Assert.That(webhook.Authority).IsEqualTo(new Uri("https://login.microsoftonline.com"));
  }

  [Test]
  [Arguments("", "nothing says who may post to it")]
  [Arguments("Audience=a", "does not set TenantId, AllowedApplicationId")]
  [Arguments("TenantId=common;Audience=a;AllowedApplicationId=b", "TenantId is 'common'")]
  [Arguments("TenantId=" + TENANT + ";Audience=a;AllowedApplicationId=b;Authority=http://login.example", "it is an https address")]
  [Arguments("Audience=a;SharedSecret=" + SECRET, "sets both SharedSecret and Audience")]
  [Arguments("SharedSecret=short", "at least 32 characters")]
  [Arguments("SharedSecret=" + SECRET + ";PreviousSharedSecret=short", "at least 32 characters")]
  public async Task ASourceNobodyCouldBeCheckedFor_IsRefusedAtStart_WithoutShowingTheSecretAsync(string settings, string reason) {
    using var host = _builder([.. settings.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(static s => (s.Split('=')[0], s.Split('=')[1]))]).Build();

    var refused = await Assert.That(() => host.StartAsync()).Throws<OptionsValidationException>();

    await Assert.That(refused!.Message).Contains(reason);
    await Assert.That(refused.Message).DoesNotContain("0123456789").And.DoesNotContain("short");
  }

  [Test]
  public async Task AnAuthorityThatIsNotAnAddress_IsRefusedAsync() {
    var relative = new AzureBlobWebhookOptions { TenantId = TENANT, Audience = "a", AllowedApplicationId = "b", Authority = new Uri("login", UriKind.Relative) };

    await Assert.That(relative.Refusal()).Contains("it is an https address");
  }

  [Test]
  public async Task AServiceWithNoEndpoint_DoesNotStart_AndOneWithItDoesAsync() {
    using var unmapped = _builder(("SharedSecret", SECRET)).Build();
    using var mapped = _builder(("SharedSecret", SECRET)).Build();
    mapped.Services.GetRequiredService<StorageChangeWebhooks>().MarkMapped();
    var idle = Host.CreateEmptyApplicationBuilder(null);
    idle.Services.AddWhizbangAzureBlobStorage();
    using var without = idle.Build();

    await Assert.That(() => unmapped.StartAsync()).Throws<InvalidOperationException>().WithMessageMatching("*MapWhizbangStorageChanges()*");
    foreach (var host in new[] { mapped, without }) {
      await host.StartAsync();
      await host.StopAsync();
    }
  }
}
