// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Central.Client;

/// <summary>The central service's routes, relative to its address; shared by the server and the client (#2852).</summary>
internal static class CentralRoutes {
  internal const string ROOT = "/whizbang/central";
  internal const string TOKEN = ROOT + "/token";
  internal const string JWKS = ROOT + "/jwks";
  internal const string KEYS = ROOT + "/keys";
  internal const string GET_OR_CREATE = KEYS + "/get-or-create";
  internal const string GET = KEYS + "/get";
  internal const string DESCRIBE = KEYS + "/describe";
  internal const string DESTROY = KEYS + "/destroy";

  // #3009: the selector routes for a selector that carries an age bound. Routes of their own, so a central service
  // that predates the bound answers "not found" instead of reading the request on a plain route and dropping the bound.
  internal const string GET_AGED = KEYS + "/aged/get";
  internal const string DESCRIBE_AGED = KEYS + "/aged/describe";
  internal const string DESTROY_AGED = KEYS + "/aged/destroy";
  internal const string INDEX_KEYS = KEYS + "/index-keys";
  // #3089: key versions. A central service that predates them answers "not found"; a client asks for earlier versions only
  // of a key past its first, which only a central service that rotates can have made.
  internal const string VERSIONS = KEYS + "/versions";
  internal const string ROTATE = KEYS + "/rotate";
  internal const string RETIRE_VERSIONS = KEYS + "/versions/retire";
  internal const string ERASURE_SEQUENCE = KEYS + "/erasures/sequence";
  internal const string ERASURES = KEYS + "/erasures";
  internal const string ENROLLMENT = ROOT + "/enrollment";
  internal const string KEY_MIGRATION = ROOT + "/key-migration";

  /// <summary>The name of the HTTP client the central-service client sends through.</summary>
  internal const string HTTP_CLIENT = "Whizbang.Central";

  /// <summary>The audience a service's assertion names, and the issuer of every access token, unless configured.</summary>
  internal const string DEFAULT_ISSUER = "whizbang-central";
}
