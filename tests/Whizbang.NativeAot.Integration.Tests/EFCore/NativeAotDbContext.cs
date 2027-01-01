// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Whizbang.Data.EFCore.Custom;

// The assembly's root namespace, not EFCore: the generated schema extension (in <context namespace>.Generated) calls the
// generated perspective-association extension (in <assembly name>.Generated) unqualified, so a context declared in any
// other namespace does not compile once it has perspectives (reported with #3121).
namespace Whizbang.NativeAot.Integration.Tests;

/// <summary>The application's context, as a consumer declares it; the generator adds the Whizbang tables.</summary>
[WhizbangDbContext(Schema = "public")]
public partial class NativeAotDbContext(DbContextOptions<NativeAotDbContext> options) : DbContext(options) {
}
