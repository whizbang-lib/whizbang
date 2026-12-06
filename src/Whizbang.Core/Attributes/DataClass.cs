// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Attributes;

/// <summary>
/// The classifications a <see cref="ProtectedAttribute">protected</see> member can carry. The classification is part of
/// the unit of the encryption key: a member is encrypted under its subject's key for (subject, class, purpose), so a class
/// can be erased or retained independently of the subject's other classes.
/// </summary>
/// <remarks>
/// The set is open: any non-empty string is a class, so a service names its own with a constant of its own
/// (<c>public const string Biometric = "Biometric";</c>). These are the turnkey ones; <see cref="Other"/> is the catch-all
/// when no named class fits.
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#data-classes</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyRefTests.cs</tests>
public static class DataClass {
  // Named as the values they hold, so an attribute reads as the classification it declares: [Protected(DataClass.Health)].
#pragma warning disable IDE1006
  /// <summary>Personal data about a natural person (the GDPR preset).</summary>
  public const string PersonalData = "PersonalData";

  /// <summary>Health data.</summary>
  public const string Health = "Health";

  /// <summary>Financial data, often retained under a different legal basis than personal data.</summary>
  public const string Financial = "Financial";

  /// <summary>Any other sensitive data; pair it with a purpose to keep its buckets independently erasable.</summary>
  public const string Other = "Other";
#pragma warning restore IDE1006
}
