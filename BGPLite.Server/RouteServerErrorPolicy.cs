using BGPLite.Protocol;

namespace BGPLite.Server;

/// <summary>
/// BGPLite's product-level BGP error handling policy, encoding recorded design decisions D2, D5,
/// and D17 outside the reusable <c>BGPLite.Protocol</c> library:
/// <list type="bullet">
/// <item><b>D2</b>: unparseable classic NLRI / UPDATE body errors discard the frame and keep the
/// session up rather than resetting the session (remote session-kill defense).</item>
/// <item><b>D5</b>: <c>AS_TRANS</c> inside <c>AS4_PATH</c> is rejected (discarded per RFC 6793 §6).</item>
/// <item><b>D17</b>: unrecognized well-known attributes use treat-as-withdraw instead of session
/// reset; unparseable MP IPv6/Unicast values take RFC 7606 §3(j) AFI/SAFI disable, while IPv4 MP,
/// duplicate MP attributes, and MP flags conflicts remain session resets.</item>
/// </list>
/// </summary>
public sealed class RouteServerErrorPolicy : IBgpProtocolErrorPolicy
{
    /// <summary>Singleton instance used by BGPLite route-server sessions.</summary>
    public static RouteServerErrorPolicy Instance { get; } = new();

    /// <summary>
    /// Matching inbound attribute-validation options for <see cref="UpdateCodec.ParseRouteAttributes"/>
    /// (eBGP-only empty AS_PATH rejection per D25, AS_TRANS rejection in AS4_PATH per D5, and
    /// keep-alive treat-as-withdraw for unrecognized well-known attributes per D17).
    /// </summary>
    public static BgpUpdateValidationOptions ValidationOptions { get; } = new(
        Role: BgpSessionRole.External,
        RejectAsTransInAs4Path: true,
        SessionResetOnUnrecognizedWellKnown: false);

    private RouteServerErrorPolicy() { }

    /// <inheritdoc />
    public BgpProtocolErrorAction Decide(in BgpProtocolErrorContext error) => error.Kind switch
    {
        // D2: discard unparseable classic NLRI / UPDATE body without resetting the session.
        BgpProtocolErrorKind.UnparseableNlri or BgpProtocolErrorKind.MalformedUpdateBody =>
            BgpProtocolErrorAction.DiscardFrame,

        // D17: unrecognized well-known attributes take treat-as-withdraw instead of session reset.
        BgpProtocolErrorKind.UnrecognizedWellKnownAttribute =>
            BgpProtocolErrorAction.TreatAsWithdraw,

        // D5: defensive rejection of AS_TRANS inside AS4_PATH (RFC 6793 §6 attribute discard).
        BgpProtocolErrorKind.AsTransInAs4Path =>
            BgpProtocolErrorAction.DiscardAttribute,

        // D17 MP carve-out: IPv6/Unicast takes RFC 7606 §3(j) AFI/SAFI disable; IPv4/Unicast resets.
        BgpProtocolErrorKind.UnparseableMpValue when error.Afi == BgpConstants.Afi.IPv6 && error.Safi == BgpConstants.Safi.Unicast =>
            BgpProtocolErrorAction.DisableAfiSafi,

        BgpProtocolErrorKind.UnparseableMpValue =>
            BgpProtocolErrorAction.SessionReset,

        // D17 MP carve-out: duplicate MP or MP flags conflicts always reset per RFC 7606 §3(g) / RFC 4760 §4.
        BgpProtocolErrorKind.DuplicateMpAttribute or BgpProtocolErrorKind.MpAttributeFlagsConflict =>
            BgpProtocolErrorAction.SessionReset,

        // RFC 4760 §8: unnegotiated/unsupported MP family discards the UPDATE and keeps session up.
        BgpProtocolErrorKind.UnsupportedMpAddressFamily =>
            BgpProtocolErrorAction.DiscardFrame,

        _ => error.RfcRecommendedAction
    };
}
