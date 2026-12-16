namespace ouRoute.Shared.Crypto;

/// <summary>
/// Public Ed25519 verification key embedded into ouRoute client builds.
/// Private signing key and pro_master.key are NEVER stored in source control.
/// </summary>
public static class OuRouteKeys
{
    public const string DefaultPublicEd25519KeyBase64 = "sRoCdCseO1c3p3dL+KjiIaIG+gMQj2bpTDD9InViWX4=";
}