// Snippets for RequiresCapabilityRegistryGenerator
// This file is excluded from compilation and embedded as a resource.

namespace Whizbang.Generators.Templates.Snippets;

internal static class RequiredCapabilitySnippets {

  internal static void Registrations() {
    #region REGISTRATION
    global::Whizbang.Core.OperatingMode.RequiredCapabilities.Register(typeof(__TYPE__), "__CAPABILITY__");
    #endregion
  }

}
