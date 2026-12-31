// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Configuration;

namespace Whizbang.Storage.AzureBlob;

/// <summary>
/// Who may post storage events to the webhook source (#3241), bound from <c>Whizbang:Storage:AzureBlob:Changes:Webhook</c>.
/// Event Grid proves itself with a Microsoft Entra token (<see cref="TenantId"/>, <see cref="Audience"/> and
/// <see cref="AllowedApplicationId"/>), or, as the explicit alternative, with a <see cref="SharedSecret"/>. Exactly one of
/// the two is set; the service does not start otherwise.
/// </summary>
/// <docs>fundamentals/storage/azure-blob-change-events#who-may-post</docs>
/// <tests>tests/Whizbang.Storage.AzureBlob.Component.Tests/AzureBlobWebhookConfigurationTests.cs</tests>
public sealed class AzureBlobWebhookOptions {
  /// <summary>The fewest characters a shared secret may have.</summary>
  public const int MINIMUM_SECRET_LENGTH = 32;

  /// <summary>The Microsoft Entra tenant that issues Event Grid's token (<c>TenantId</c>), a GUID.</summary>
  public string? TenantId { get; set; }

  /// <summary>
  /// The token's audience (<c>Audience</c>): the application id, or the application id URI, that the event subscription names
  /// for its Microsoft Entra delivery, exactly as the token carries it.
  /// </summary>
  public string? Audience { get; set; }

  /// <summary>
  /// The only application whose token is accepted (<c>AllowedApplicationId</c>): the application id of the tenant's
  /// <c>Microsoft.EventGrid</c> service principal, which differs between Azure clouds.
  /// </summary>
  public string? AllowedApplicationId { get; set; }

  /// <summary>Microsoft Entra's address (<c>Authority</c>); the public cloud's by default.</summary>
  public Uri Authority { get; set; } = new("https://login.microsoftonline.com");

  /// <summary>
  /// The secret Event Grid sends as <c>Authorization: Bearer</c>, set as a secret delivery property of the event subscription
  /// (<c>SharedSecret</c>); at least <see cref="MINIMUM_SECRET_LENGTH"/> characters. Never logged.
  /// </summary>
  public SensitiveString? SharedSecret { get; set; }

  /// <summary>
  /// The secret before the current one (<c>PreviousSharedSecret</c>), accepted too, so changing it loses no event: Event Grid
  /// does not deliver again what was refused.
  /// </summary>
  public SensitiveString? PreviousSharedSecret { get; set; }

  /// <summary>Why nobody could be let in, or too many could, or <see langword="null"/>.</summary>
  /// <returns>The refusal.</returns>
  internal string? Refusal() {
    const string section = AzureBlobStorageOptions.CHANGES_SECTION + ":Webhook";
    List<string> set = [.. _entra().Where(static k => !string.IsNullOrWhiteSpace(k.Value)).Select(static k => k.Key)];
    if (SharedSecret is not null) {
      if (set.Count > 0) {
        return $"{section} sets both {nameof(SharedSecret)} and {string.Join(", ", set)}. Keep the Microsoft Entra settings, or the shared secret, not both.";
      }
      return SharedSecret.Reveal().Length < MINIMUM_SECRET_LENGTH || PreviousSharedSecret?.Reveal().Length < MINIMUM_SECRET_LENGTH
        ? $"{section}:{nameof(SharedSecret)} and {nameof(PreviousSharedSecret)} have at least {MINIMUM_SECRET_LENGTH} characters."
        : null;
    }
    if (set.Count == 0) {
      return $"{AzureBlobStorageOptions.CHANGES_SECTION}:{nameof(AzureBlobChangeOptions.Source)} is {nameof(AzureBlobChangeSource.EventGridWebhook)}, "
        + $"and nothing says who may post to it. Set {nameof(TenantId)}, {nameof(Audience)} and {nameof(AllowedApplicationId)} in {section} to accept "
        + $"Event Grid's Microsoft Entra token, or {section}:{nameof(SharedSecret)}.";
    }
    List<string> missing = [.. _entra().Select(static k => k.Key).Except(set)];
    if (missing.Count > 0) {
      return $"{section} does not set {string.Join(", ", missing)}. The tenant, the audience and the allowed application are all needed to check Event Grid's token.";
    }
    if (!Guid.TryParse(TenantId, out _)) {
      return $"{section}:{nameof(TenantId)} is '{TenantId}'; it is the id of one tenant, a GUID.";
    }
    return Authority.IsAbsoluteUri && Authority.Scheme == Uri.UriSchemeHttps
      ? null
      : $"{section}:{nameof(Authority)} is '{Authority}'; it is an https address.";
  }

  private (string Key, string? Value)[] _entra() =>
    [(nameof(TenantId), TenantId), (nameof(Audience), Audience), (nameof(AllowedApplicationId), AllowedApplicationId)];
}
