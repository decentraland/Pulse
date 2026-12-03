namespace Pulse.Peers;

public sealed class SceneListenerOptions
{
    public const string SECTION_NAME = "SceneListener";

    /// <summary>
    ///     Single cumulative budget for a scene-listener announcement, in parcels: Σ of nominal
    ///     rect areas across every realm, plus a fixed charge per announced realm for the overhead
    ///     a parcel count cannot see (see <c>FieldValidator.REALM_BUDGET_COST</c>). Announcements
    ///     exceeding it are rejected — never clamped — on both the handshake and
    ///     <c>SceneListenerUpdate</c>.
    /// </summary>
    public int MaxParcels { get; set; } = 4096;

    /// <summary>
    ///     Auth-chain root wallet exempt from <see cref="MaxParcels"/> on handshakes and updates.
    ///     <c>AUTHORITATIVE_SERVER_ADDRESS</c> overrides this setting. Comparison is
    ///     case-insensitive, and an empty value disables the wallet exemption.
    /// </summary>
    public string? AuthoritativeServerAddress { get; set; }

    internal static string? ReadAuthoritativeServerAddress(IConfiguration configuration, ILogger logger)
    {
        string? configured = configuration["AUTHORITATIVE_SERVER_ADDRESS"]
            ?? configuration[$"{SECTION_NAME}:{nameof(AuthoritativeServerAddress)}"];
        string? address = configured?.Trim();
        if (string.IsNullOrEmpty(address))
        {
            logger.LogWarning("AUTHORITATIVE_SERVER_ADDRESS is missing or blank. Set it to the scene host's Ethereum address to enable its parcel-budget exemption.");
            return null;
        }

        if (EthereumAddress.IsValid(address)) return address;

        logger.LogWarning("AUTHORITATIVE_SERVER_ADDRESS is malformed. Set it to 0x followed by 40 hexadecimal digits to enable the scene host's parcel-budget exemption.");
        return null;
    }
}
