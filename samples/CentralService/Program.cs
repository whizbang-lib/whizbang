// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

// The central service in its dedicated shape (#2852): an ASP.NET Core app whose only job is to be the deployment's
// central service. Whizbang ships the library; the deployment owns this host, its TLS, its authentication of operators
// and its scaling (instances are stateless over the key database, so run as many as the load needs).

using Whizbang.Central;

var builder = WebApplication.CreateBuilder(args);

// Keys live in the key database (Whizbang:DataProtection:KeyDatabase:ConnectionString and KeyEncryptionKey, from a secret
// store); the central tables live beside them. Issuer, token lifetime and trusted cloud-identity issuers come from
// Whizbang:Central.
builder.Services.AddWhizbangCentral();
builder.Services.AddHealthChecks();

var app = builder.Build();

// Token exchange, public signing keys and the batched key endpoints. Every key endpoint needs a central-service access
// token with the operation's grant; nothing here is open.
app.MapWhizbangCentral();

// Enrollment decides who may reach keys. This sample maps it only in Development; a deployment maps it behind its own
// operator authentication (.RequireAuthorization(...)) or enrolls with the CLI against an endpoint it secures.
if (app.Environment.IsDevelopment()) {
  app.MapWhizbangCentralEnrollment();
}

app.MapHealthChecks("/health");

await app.RunAsync();
