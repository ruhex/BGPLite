using System.Net;
using BGPLite.Contracts;
using BGPLite.Protocol;
using BGPLite.Protocol.Session;
using Microsoft.Extensions.Logging;

namespace BGPLite.Server;

/// <summary>
/// Application-layer bridge mapping <see cref="BgpProtocolSession"/> diagnostics events to
/// BGPLite's structured <see cref="ILogger"/> messages and <see cref="BgpMetrics"/> counters.
/// </summary>
internal sealed class LoggerBgpSessionDiagnostics : IBgpSessionDiagnostics
{
    private readonly string _peer;
    private readonly BgpMetrics _metrics;
    private readonly ILogger _logger;

    public LoggerBgpSessionDiagnostics(string peer, BgpMetrics metrics, ILogger logger)
    {
        _peer = peer;
        _metrics = metrics;
        _logger = logger;
    }

    public void OnStateChanged(BgpFsmState oldState, BgpFsmState newState) =>
        _logger.LogDebug("FSM: {Old} → {New} for {Peer}", oldState, newState, _peer);

    public void OnConnected()
    {
        _metrics.PeerConnected();
        _logger.LogInformation("PeerConnected {Peer}", _peer);
    }

    public void OnOpenTimeout(TimeSpan timeout) =>
        _logger.LogWarning(
            "No OPEN received from {Peer} within {Timeout}s — closing (Slowloris defense)",
            _peer, timeout.TotalSeconds);

    public void OnOpenReceived(BgpOpenMessage open) =>
        _logger.LogInformation("OpenReceived from {Peer} ASN={Asn} Capabilities=[{Caps}]",
            _peer, open.Asn,
            string.Join(", ", open.Capabilities.Select(c => c.Data.Length > 0
                ? $"{c.Code}[{Convert.ToHexString(c.Data)}]"
                : $"{c.Code}")));

    public void OnOpenNegotiated(OpenNegotiation negotiation)
    {
        var peerGr = negotiation.RemoteGracefulRestart;
        _logger.LogInformation("Peer {Peer} Graceful Restart: {State}",
            _peer,
            peerGr.HasValue
                ? $"supported (restartState={peerGr.Value.RestartState}, restartTime={peerGr.Value.RestartTime}s, IPv4/Unicast forwarding={peerGr.Value.Ipv4UnicastForwarding}, IPv6/Unicast forwarding={peerGr.Value.Ipv6UnicastForwarding})"
                : "not supported");
    }

    public void OnOpenSent(BgpOpenMessage open)
    {
        _logger.LogInformation(
            "Sending OPEN: ASN={Asn} RouterId={RouterId} Capabilities=[{Caps}]",
            open.Asn, BgpConstants.UintToIPAddress(open.RouterId),
            string.Join(", ", open.Capabilities.Select(c => $"Code={c.Code}")));
        _logger.LogInformation("OpenSent to {Peer}", _peer);
    }

    public void OnOpenConfirmMessageReceived(BgpMessageType type) =>
        _logger.LogInformation("Received {Type} from {Peer} in OpenConfirm", type, _peer);

    public void OnKeepaliveSent(bool openConfirm)
    {
        if (openConfirm)
            _logger.LogDebug("KeepAliveSent to {Peer} (OPEN confirm)", _peer);
        else
            _logger.LogDebug("KeepAliveSent to {Peer}", _peer);
    }

    public void OnKeepaliveReceived() =>
        _logger.LogDebug("KeepAliveReceived from {Peer}", _peer);

    public void OnSessionEstablished(uint remoteAsn)
    {
        _metrics.SessionEstablished();
        _logger.LogInformation("SessionEstablished with {Peer} ASN={Asn}", _peer, remoteAsn);
    }

    public void OnUpdateReceived(int withdrawnCount, int nlriCount)
    {
        _metrics.UpdateReceived();
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("UpdateReceived from {Peer}: {Withdrawn} withdrawn, {Nlri} announced",
                _peer, withdrawnCount, nlriCount);
    }

    public void OnUpdateRejected(byte errorCode, byte subErrorCode, string reason)
    {
        _metrics.UpdateRejected();
        _logger.LogWarning(
            "Rejected malformed UPDATE from {Peer}: {Error}/{SubError} — {Reason}; session stays up",
            _peer, errorCode, subErrorCode, reason);
    }

    public void OnAttributesDiscarded(IReadOnlyList<byte> typeCodes) =>
        _logger.LogWarning(
            "Discarded malformed attribute(s) [{Types}] from {Peer} — routes kept (RFC 7606 attribute discard)",
            string.Join(",", typeCodes), _peer);

    public void OnNonGlobalIpv6NextHopExcluded(UInt128 nextHop, int prefixCount) =>
        _logger.LogWarning(
            "Excluded {Count} IPv6 announcement(s) from {Peer}: MP_REACH next hop {NextHop} is not a global unicast address (RFC 2545 §3)",
            prefixCount, _peer, RenderV6Address(nextHop));

    public void OnNotificationSent(byte errorCode, byte subErrorCode) =>
        _logger.LogInformation("NotificationSent to {Peer}: {Error}/{SubError}", _peer, errorCode, subErrorCode);

    public void OnNotificationReceived(byte errorCode, byte subErrorCode, byte[]? data, BgpFsmState state)
    {
        if (state == BgpFsmState.Connect)
        {
            _logger.LogWarning("NotificationReceived from {Peer} before OPEN: {Error}/{SubError}",
                _peer, errorCode, subErrorCode);
        }
        else if (state == BgpFsmState.OpenConfirm)
        {
            var dataHex = data is { Length: > 0 } ? Convert.ToHexString(data) : "(no data)";
            _logger.LogWarning(
                "Peer {Peer} sent NOTIFICATION Error={Error} SubError={SubError} Data={Data}",
                _peer, errorCode, subErrorCode, dataHex);
        }
        else
        {
            _logger.LogWarning("NotificationReceived from {Peer}: {Error}/{SubError}",
                _peer, errorCode, subErrorCode);
        }
    }

    public void OnUnexpectedMessage(BgpMessageType type, BgpFsmState state)
    {
        if (state == BgpFsmState.Connect)
            _logger.LogWarning("Unexpected message {Type} from {Peer} before OPEN — FSM error (RFC 4271 §8.2.2)", type, _peer);
        else if (state == BgpFsmState.OpenConfirm)
            _logger.LogWarning("Unexpected message {Type} from {Peer} in OpenConfirm — FSM error (RFC 4271 §8.2.2)", type, _peer);
        else
            _logger.LogWarning("Unexpected message {Type} from {Peer} in Established — FSM error", type, _peer);
    }

    public void OnHoldTimerExpired(BgpFsmState state, TimeSpan holdTime)
    {
        if (state == BgpFsmState.OpenConfirm)
            _logger.LogWarning(
                "Hold timer expired for {Peer} in OpenConfirm (no KEEPALIVE within {Hold}s) — closing",
                _peer, holdTime.TotalSeconds);
        else
            _logger.LogWarning("Hold timer expired for {Peer} (no message for {Hold}s)",
                _peer, (ushort)holdTime.TotalSeconds);
    }

    public void OnKeepaliveSendFailed(IOException exception) =>
        _logger.LogWarning(exception, "Keepalive send to {Peer} failed/timed out — tearing down", _peer);

    public void OnRouteRefreshReceived(ushort afi, byte safi) =>
        _logger.LogInformation("RouteRefresh received from {Peer} for AFI={Afi} SAFI={Safi}", _peer, afi, safi);

    public void OnRouteRefreshIgnored(ushort afi, byte safi, string reason) =>
        _logger.LogWarning("RouteRefresh ignored from {Peer} ({Afi}/{Safi}): {Reason}", _peer, afi, safi, reason);

    public void OnRouteRefreshRateLimited(TimeSpan elapsed) =>
        _logger.LogDebug("RouteRefresh rate-limited from {Peer} (last refresh {Ago} ago)", _peer, elapsed);

    public void OnAfiSafiDisabled(ushort afi, byte safi, byte errorCode, byte subErrorCode, string reason) =>
        _logger.LogWarning(
            "Unparseable MP attribute from {Peer} (AFI={Afi}/SAFI={Safi}): {Error}/{SubError} — {Reason}; disabling family for this session (RFC 7606 §3(j))",
            _peer, afi, safi, errorCode, subErrorCode, reason);

    public void OnMpSessionReset(ushort afi, byte safi, byte errorCode, byte subErrorCode, string reason) =>
        _logger.LogWarning(
            "Unparseable MP attribute from {Peer} (AFI={Afi}/SAFI={Safi}): {Error}/{SubError} — {Reason}; session reset (RFC 7606 §3(j))",
            _peer, afi, safi, errorCode, subErrorCode, reason);

    public void OnProtocolError(byte errorCode, byte subErrorCode, string reason, Exception exception) =>
        _logger.LogWarning(exception, "BGP error from {Peer}: {Error}/{SubError}", _peer, errorCode, subErrorCode);

    public void OnParseError(Exception exception) =>
        _logger.LogError(exception, "Parse error from {Peer}", _peer);

    public void OnPeerClosed(BgpFsmState state, IOException? exception)
    {
        if (state == BgpFsmState.Established)
        {
            _logger.LogWarning("Peer {Peer} closed the TCP connection during Established", _peer);
        }
        else
        {
            var phase = state switch
            {
                BgpFsmState.Connect => "before sending OPEN",
                BgpFsmState.OpenSent => "while sending local OPEN/KEEPALIVE (OpenSent)",
                BgpFsmState.OpenConfirm => "during OPEN/KEEPALIVE handshake (OpenConfirm)",
                _ => $"in state {state}"
            };
            _logger.LogWarning("Peer {Peer} closed the TCP connection {Phase}", _peer, phase);
        }

        if (exception is not null)
            _logger.LogDebug(exception, "IOException details for {Peer}", _peer);
    }

    public void OnSessionCancelled() =>
        _logger.LogInformation("SessionClosed (cancelled) with {Peer}", _peer);

    public void OnSessionFault(Exception exception) =>
        _logger.LogError(exception, "Session error with {Peer}", _peer);

    public void OnLoopFault(string loopName, Exception exception) =>
        _logger.LogWarning(exception, "{Label} loop faulted for {Peer}", loopName, _peer);

    public void OnInitialAdvertisementEnded(Exception exception) =>
        _logger.LogWarning(exception, "Initial route dump for {Peer} ended with the session", _peer);

    public void OnCeaseOnShutdown(bool sent, Exception? exception)
    {
        if (exception is not null)
            _logger.LogDebug(exception, "Failed to send Cease to {Peer} on shutdown", _peer);
        else if (sent)
            _logger.LogInformation("Cease sent to {Peer} on shutdown", _peer);
        else
            _logger.LogDebug("Cease to {Peer} on shutdown did not complete (cancelled or disposed)", _peer);
    }

    public void OnMarkedSilentClose() =>
        _logger.LogInformation("Session {Peer} marked for silent close", _peer);

    public void OnSessionClosed(bool wasEstablished)
    {
        if (wasEstablished)
            _metrics.SessionClosed();
        _metrics.PeerDisconnected();
        _logger.LogInformation("SessionClosed with {Peer}", _peer);
    }

    private static string RenderV6Address(UInt128 address)
    {
        var bytes = new byte[16];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)(address >> (120 - i * 8));
        return new IPAddress(bytes).ToString();
    }
}
