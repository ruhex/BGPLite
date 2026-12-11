using BGPLite.Protocol;
using BGPLite.Server;

namespace BGPLite.Tests;

/// <summary>
/// Unit tests for the Phase 1 protocol de-productization: <see cref="IBgpProtocolErrorPolicy"/>,
/// <see cref="RouteServerErrorPolicy"/>, <see cref="BgpUpdateValidationOptions"/> (eBGP vs iBGP,
/// AS_TRANS in AS4_PATH, unrecognized well-known reset flag), <see cref="BgpOutboundPathAttributes"/>,
/// MED/LOCAL_PREF codecs, and <see cref="BgpMpParseException"/> AFI/SAFI metadata.
/// </summary>
public class ProtocolPolicyAndBuilderTests
{
    private static BgpUpdateMessage BuildUpdateWithAttributes(params PathAttribute[] attrs) => new()
    {
        PathAttributes = [.. attrs],
        Nlri = [new IpPrefix(0xC0000200, 24)]
    };

    [Fact]
    public void RfcStrictPolicy_AlwaysReturnsRfcRecommendedAction()
    {
        var errors = new[]
        {
            new BgpProtocolErrorContext(BgpProtocolErrorKind.UnparseableNlri, 3, 10, BgpProtocolErrorAction.SessionReset),
            new BgpProtocolErrorContext(BgpProtocolErrorKind.UnrecognizedWellKnownAttribute, 3, 2, BgpProtocolErrorAction.SessionReset),
            new BgpProtocolErrorContext(BgpProtocolErrorKind.UnparseableMpValue, 3, 1, BgpProtocolErrorAction.SessionReset, BgpConstants.Afi.IPv6, BgpConstants.Safi.Unicast),
            new BgpProtocolErrorContext(BgpProtocolErrorKind.AsTransInAs4Path, 3, 11, BgpProtocolErrorAction.Ignore),
        };

        foreach (var error in errors)
            Assert.Equal(error.RfcRecommendedAction, BgpProtocolErrorPolicy.RfcStrict.Decide(in error));
    }

    [Fact]
    public void RouteServerErrorPolicy_AppliesRecordedDecisions_D2_D5_D17()
    {
        var policy = RouteServerErrorPolicy.Instance;

        // D2: unparseable NLRI discards frame
        Assert.Equal(BgpProtocolErrorAction.DiscardFrame,
            policy.Decide(new BgpProtocolErrorContext(BgpProtocolErrorKind.UnparseableNlri, 3, 10, BgpProtocolErrorAction.SessionReset)));

        // D17: unrecognized well-known uses treat-as-withdraw
        Assert.Equal(BgpProtocolErrorAction.TreatAsWithdraw,
            policy.Decide(new BgpProtocolErrorContext(BgpProtocolErrorKind.UnrecognizedWellKnownAttribute, 3, 2, BgpProtocolErrorAction.SessionReset)));

        // D5: AS_TRANS in AS4_PATH discards attribute
        Assert.Equal(BgpProtocolErrorAction.DiscardAttribute,
            policy.Decide(new BgpProtocolErrorContext(BgpProtocolErrorKind.AsTransInAs4Path, 3, 11, BgpProtocolErrorAction.Ignore)));

        // D17 MP carve-out: IPv6/Unicast disables family, IPv4/Unicast resets, duplicate/flags reset
        Assert.Equal(BgpProtocolErrorAction.DisableAfiSafi,
            policy.Decide(new BgpProtocolErrorContext(BgpProtocolErrorKind.UnparseableMpValue, 3, 1, BgpProtocolErrorAction.SessionReset, BgpConstants.Afi.IPv6, BgpConstants.Safi.Unicast)));
        Assert.Equal(BgpProtocolErrorAction.SessionReset,
            policy.Decide(new BgpProtocolErrorContext(BgpProtocolErrorKind.UnparseableMpValue, 3, 1, BgpProtocolErrorAction.SessionReset, BgpConstants.Afi.IPv4, BgpConstants.Safi.Unicast)));
        Assert.Equal(BgpProtocolErrorAction.SessionReset,
            policy.Decide(new BgpProtocolErrorContext(BgpProtocolErrorKind.DuplicateMpAttribute, 3, 1, BgpProtocolErrorAction.SessionReset)));
        Assert.Equal(BgpProtocolErrorAction.SessionReset,
            policy.Decide(new BgpProtocolErrorContext(BgpProtocolErrorKind.MpAttributeFlagsConflict, 3, 4, BgpProtocolErrorAction.SessionReset)));
    }

    [Fact]
    public void ParseRouteAttributes_EmptyAsPath_AllowedForInternal_RejectedForExternal()
    {
        var update = BuildUpdateWithAttributes(
            AttributeHelper.WriteOrigin(BgpOrigin.Igp),
            AttributeHelper.WriteAsPath([], fourByteAsn: true),
            AttributeHelper.WriteNextHop(0xC0000201));

        // iBGP (RFC 4271 §5.1.2): empty AS_PATH is valid
        var ibgpAttrs = UpdateCodec.ParseRouteAttributes(
            update,
            fourByteAsnSession: true,
            localRouterId: 0x0A000001,
            mpReachV6Present: false,
            options: BgpUpdateValidationOptions.RfcStrict(BgpSessionRole.Internal));
        Assert.Empty(ibgpAttrs.AsPath);

        // eBGP (D25): empty AS_PATH is rejected as Malformed AS_PATH
        var ex = Assert.Throws<BgpNotificationException>(() =>
            UpdateCodec.ParseRouteAttributes(
                update,
                fourByteAsnSession: true,
                localRouterId: 0x0A000001,
                mpReachV6Present: false,
                options: BgpUpdateValidationOptions.RfcStrict(BgpSessionRole.External)));
        Assert.Equal(BgpConstants.SubError.MalformedAsPath, ex.SubErrorCode);
    }

    [Fact]
    public void ParseRouteAttributes_UnrecognizedWellKnown_SessionResetFlagFollowsPolicy()
    {
        var update = BuildUpdateWithAttributes(
            AttributeHelper.WriteOrigin(BgpOrigin.Igp),
            AttributeHelper.WriteAsPath([65002], fourByteAsn: true),
            AttributeHelper.WriteNextHop(0xC0000201),
            new PathAttribute { Flags = BgpConstants.Attribute.FlagTransitive, TypeCode = 99, Data = [0x01] });

        var strictEx = Assert.Throws<BgpNotificationException>(() =>
            UpdateCodec.ParseRouteAttributes(update, true, 0x0A000001, false, BgpUpdateValidationOptions.RfcStrict()));
        Assert.Equal(BgpConstants.SubError.UnrecognizedWellKnownAttribute, strictEx.SubErrorCode);
        Assert.True(strictEx.SessionResetRequired);

        var rsEx = Assert.Throws<BgpNotificationException>(() =>
            UpdateCodec.ParseRouteAttributes(update, true, 0x0A000001, false, RouteServerErrorPolicy.ValidationOptions));
        Assert.Equal(BgpConstants.SubError.UnrecognizedWellKnownAttribute, rsEx.SubErrorCode);
        Assert.False(rsEx.SessionResetRequired);
    }

    [Fact]
    public void ParseRouteAttributes_AsTransInAs4Path_AllowedUnderRfcStrict_DiscardedUnderRouteServer()
    {
        var as4WithAsTrans = new PathAttribute
        {
            Flags = BgpConstants.Attribute.FlagOptional | BgpConstants.Attribute.FlagTransitive,
            TypeCode = BgpConstants.Attribute.As4Path,
            Data = [BgpConstants.AsPath.AsSequence, 1, 0x00, 0x00, 0x5B, 0xA0] // AS 23456
        };
        var update = BuildUpdateWithAttributes(
            AttributeHelper.WriteOrigin(BgpOrigin.Igp),
            AttributeHelper.WriteAsPath([65002, 23456], fourByteAsn: false),
            AttributeHelper.WriteNextHop(0xC0000201),
            as4WithAsTrans);

        // Under RfcStrict: AS4_PATH is accepted and merged
        var strict = UpdateCodec.ParseRouteAttributes(update, false, 0x0A000001, false, BgpUpdateValidationOptions.RfcStrict());
        Assert.Empty(strict.DiscardedAttributes);
        Assert.Equal([65002u, 23456u], strict.AsPath);

        // Under RouteServer (D5): AS4_PATH is discarded per RFC 6793 §6
        var rs = UpdateCodec.ParseRouteAttributes(update, false, 0x0A000001, false, RouteServerErrorPolicy.ValidationOptions);
        Assert.Contains(BgpConstants.Attribute.As4Path, rs.DiscardedAttributes);
    }

    [Fact]
    public void BuildPathAttributes_GeneralMultiHop_FourByteAndTwoByteSessions()
    {
        var spec4 = new BgpOutboundPathAttributes
        {
            Origin = BgpOrigin.Incomplete,
            AsPath = [65001u, 200000u, 65002u],
            FourByteAsnSession = true,
            NextHop = 0xC0000201,
            Med = 50,
            LocalPref = 150,
            Communities = [CommunityCodec.Parse("65001:100")],
            LargeCommunities = [(200000u, 1u, 2u)],
        };

        var attrs4 = UpdateCodec.BuildPathAttributes(spec4);
        Assert.Equal(
            [
                BgpConstants.Attribute.Origin,
                BgpConstants.Attribute.AsPath,
                BgpConstants.Attribute.NextHop,
                BgpConstants.Attribute.Med,
                BgpConstants.Attribute.LocalPref,
                BgpConstants.Attribute.Community,
                BgpConstants.Attribute.LargeCommunity,
            ],
            attrs4.Select(a => a.TypeCode).ToArray());
        Assert.Equal(BgpOrigin.Incomplete, AttributeHelper.ReadOrigin(attrs4[0]));
        Assert.Equal([65001u, 200000u, 65002u], AttributeHelper.ReadAsPath(attrs4[1], fourByteAsn: true));
        Assert.Equal(50u, AttributeHelper.ReadMed(attrs4[3]));
        Assert.Equal(150u, AttributeHelper.ReadLocalPref(attrs4[4]));

        // 2-byte session tunnels 4-octet ASN via AS_TRANS + AS4_PATH
        var attrs2 = UpdateCodec.BuildPathAttributes(spec4 with { FourByteAsnSession = false });
        var asPath2 = attrs2.Single(a => a.TypeCode == BgpConstants.Attribute.AsPath);
        var as4Path2 = attrs2.Single(a => a.TypeCode == BgpConstants.Attribute.As4Path);
        Assert.Equal([65001u, BgpConstants.AsPath.AsTrans, 65002u], AttributeHelper.ReadAsPath(asPath2, fourByteAsn: false));
        Assert.Equal([65001u, 200000u, 65002u], AttributeHelper.ReadAs4Path(as4Path2));
    }

    [Fact]
    public void BuildPathAttributes_EmptyAsPath_AndOmittedNextHop_SupportedForIbgpOrV6()
    {
        var attrs = UpdateCodec.BuildPathAttributes(new BgpOutboundPathAttributes
        {
            Origin = BgpOrigin.Igp,
            AsPath = [],
            FourByteAsnSession = true,
            NextHop = null,
            LocalPref = 100
        });

        Assert.DoesNotContain(attrs, a => a.TypeCode == BgpConstants.Attribute.NextHop);
        var asPath = attrs.Single(a => a.TypeCode == BgpConstants.Attribute.AsPath);
        Assert.Empty(asPath.Data);
        Assert.Equal(100u, AttributeHelper.ReadLocalPref(attrs.Single(a => a.TypeCode == BgpConstants.Attribute.LocalPref)));
    }

    [Fact]
    public void ReadMed_And_ReadLocalPref_RejectWrongLengths()
    {
        var badMed = new PathAttribute { Flags = BgpConstants.Attribute.FlagOptional, TypeCode = BgpConstants.Attribute.Med, Data = [0, 1] };
        var badLp = new PathAttribute { Flags = BgpConstants.Attribute.FlagTransitive, TypeCode = BgpConstants.Attribute.LocalPref, Data = [0, 1, 2] };

        var medEx = Assert.Throws<BgpParseException>(() => AttributeHelper.ReadMed(badMed));
        Assert.Equal(BgpConstants.SubError.AttributeLengthError, medEx.SubErrorCode);

        var lpEx = Assert.Throws<BgpParseException>(() => AttributeHelper.ReadLocalPref(badLp));
        Assert.Equal(BgpConstants.SubError.AttributeLengthError, lpEx.SubErrorCode);
    }

    [Fact]
    public void BgpMpParseException_ExposesAfiSafiAndIsIpv4()
    {
        var v6 = new BgpMpParseException("bad v6", BgpConstants.Afi.IPv6, BgpConstants.Safi.Unicast);
        Assert.Equal(BgpConstants.Afi.IPv6, v6.Afi);
        Assert.Equal(BgpConstants.Safi.Unicast, v6.Safi);
        Assert.False(v6.IsIpv4);

        var v4 = new BgpMpParseException("bad v4", isIpv4: true);
        Assert.Equal(BgpConstants.Afi.IPv4, v4.Afi);
        Assert.Equal(BgpConstants.Safi.Unicast, v4.Safi);
        Assert.True(v4.IsIpv4);
    }
}
