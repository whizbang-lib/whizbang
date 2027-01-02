using System.Runtime.CompilerServices;

#region NAMESPACE
namespace __NAMESPACE__;
#endregion

#region HEADER
// This region gets replaced with generated header + timestamp
#endregion

/// <summary>
/// Module initializer to register message-derived types for polymorphic serialization.
/// Registers all IEvent, ICommand, and IMessage implementations discovered in this assembly
/// with JsonContextRegistry for AOT-compatible polymorphic serialization.
/// </summary>
public static class MessageJsonContextInitializer {
  /// <summary>Registers all discovered message types for polymorphic serialization with JsonContextRegistry.</summary>
  // CA2255: Intentional use of ModuleInitializer in library code for AOT-compatible JSON context registration
#pragma warning disable CA2255
  [ModuleInitializer]
#pragma warning restore CA2255
  public static void Initialize() {
    // Register JSON contexts
    global::Whizbang.Core.Serialization.JsonContextRegistry.RegisterContext(MessageJsonContext.Default);

    #region DERIVED_TYPE_REGISTRATIONS
    // This region will be replaced with RegisterDerivedType calls for each message type
    #endregion

    #region MESSAGE_CONTRACTS
    // This region will be replaced with MessageContracts.Register calls for each message type above version 1 or with a
    // key of its own (#3372)
    #endregion

    #region FORMER_MEMBER_NAMES
    // This region will be replaced with FormerMemberNames.Register calls for each member a message had under another name
    // in an earlier version (#3375)
    #endregion

    #region STORED_VECTOR_PATHS
    // This region will be replaced with StoredVectorPaths.Register calls for each event type with a vector property
    // whose stored form may be packed binary32 (#2624)
    #endregion

    #region PROTECTED_TYPES
    // This region will be replaced with ProtectedTypes.Register calls for each command or event with a [Protected]
    // member (#2850)
    #endregion

    #region REQUIRED_MEMBER_DECLARATIONS
    // This region will be replaced with DeclaredRequiredMembers.Register calls for each type a perspective model
    // shares with an event or another message: their reader tolerates a missing required member (#1874)
    #endregion
  }
}
