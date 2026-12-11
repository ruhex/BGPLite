# BGPLite

A lightweight BGP-4 route server for dynamic IPv4/IPv6 prefix provisioning. Peers register through an HTTP management API, subscribe to prefix lists, ASNs, or custom URLs/prefixes, and receive curated routes over eBGP.

BGPLite is a **route server application**, not a forwarding router (no transit traffic, no FIB).

> **Looking for the standalone BGP-4 protocol library?**
> This repository contains the **server application** only (routing table, prefix providers, HTTP management API, SQLite storage, Docker image).
> The zero-dependency BGP-4 wire codec, OPEN/capability negotiation, RFC 7606 engine, and passive session FSM live in a separate repository and NuGet package:
> **[`ruhex/BGPLite.Protocol`](https://github.com/ruhex/BGPLite.Protocol)** · [NuGet (`BGPLite.Protocol`)](https://www.nuget.org/packages/BGPLite.Protocol).

Production instance: `bgp.vhex.dev`.

<p align="center">
  <a href="https://github.com/ruhex/BGPLite/actions/workflows/ci.yml"><img alt="CI" src="https://github.com/ruhex/BGPLite/actions/workflows/ci.yml/badge.svg"></a>
  <a href="https://github.com/ruhex/BGPLite/actions/workflows/codeql.yml"><img alt="CodeQL" src="https://github.com/ruhex/BGPLite/actions/workflows/codeql.yml/badge.svg"></a>
  <a href="https://github.com/ruhex/BGPLite/releases"><img alt="Release" src="https://img.shields.io/github/v/release/ruhex/BGPLite?logo=github"></a>
  <a href="https://github.com/ruhex/BGPLite/pkgs/container/bgplite"><img alt="Docker" src="https://img.shields.io/badge/ghcr.io-bgplite-2496ed?logo=docker"></a>
  <a href="https://www.nuget.org/packages/BGPLite.Protocol"><img alt="BGPLite.Protocol NuGet" src="https://img.shields.io/nuget/v/BGPLite.Protocol?label=BGPLite.Protocol"></a>
  <a href="https://dotnet.microsoft.com/"><img alt=".NET" src="https://img.shields.io/badge/.NET-10-512bd4?logo=dotnet"></a>
  <a href="LICENSE"><img alt="License: MIT" src="https://img.shields.io/github/license/ruhex/BGPLite?color=blue"></a>
</p>

## Features

- **BGP route server (powered by [`BGPLite.Protocol`](https://github.com/ruhex/BGPLite.Protocol)):** passive eBGP over TCP/179, IPv4 & IPv6 Unicast (MP-BGP), 4-octet ASNs, Route Refresh, Standard & Large Communities, optional per-peer TCP-MD5 on Linux, per-peer `MaxPrefix` caps, exact-union CIDR aggregation, and resilient RFC 7606 error handling (`RouteServerErrorPolicy`).
- **Dynamic prefix provisioning:** pluggable sources (`http`, `file`, `asn` via RIPEstat) with in-memory TTL caching and stale-on-failure fallback, plus per-peer custom prefixes, custom ASNs, and user-managed URL sources.
- **Management & persistence:** JSON HTTP management API (loopback by default, CSRF/CORS/rate-limit hardened) backed by SQLite via EF Core, hot-reloadable YAML config, and auto-registration of connecting peers with a configurable default prefix set.
- **Deployment:** GHCR Docker image (`linux/amd64`), self-contained single-file binaries (`linux-x64`, `linux-arm64`, `win-x64`).

## Architecture

```
  operator ──HTTP──► Management API (ApiPort, default 5001) + SQLite (EF Core)
                           │ per-peer subscriptions & filters
  BGP peer ─TCP/179─► BgpServer / BgpSession (adapter over BGPLite.Protocol)
                           │
                           ├──► Providers (RIPEstat / http / file, TTL cache)
                           └──► Routing (owner-tagged RouteTable, filters, aggregation)
```

Seven layered server projects consuming `BGPLite.Protocol` via NuGet — dependency boundaries are enforced by `LayeringTests` and `CompositionContractTests`. See [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) and [`docs/DESIGN_DECISIONS.md`](docs/DESIGN_DECISIONS.md) for details.

## Quick start

> Binding TCP port `179` requires `root` or `CAP_NET_BIND_SERVICE` on Linux.

### Docker

```bash
cp appsettings.Example.yml appsettings.yml   # edit before running
docker run -d --name bgplite \
  --network host \
  -v "$PWD/appsettings.yml:/app/appsettings.yml:ro" \
  -v "$PWD/data:/app/data" \
  ghcr.io/ruhex/bgplite:latest
```

Or with Docker Compose:

```bash
cp appsettings.Example.yml appsettings.yml
docker compose up -d
```

### Prebuilt binary

Download from [Releases](https://github.com/ruhex/BGPLite/releases):

```bash
tar xzf bgplite-v1.6.0-linux-x64.tar.gz
cp appsettings.Example.yml appsettings.yml
sudo ./BGPLite
```

### From source

Requires the .NET 10 SDK (`global.json`):

```bash
git clone https://github.com/ruhex/BGPLite && cd BGPLite
cp appsettings.Example.yml appsettings.yml
sudo dotnet run --project BGPLite -c Release
```

## Configuration

BGPLite reads `appsettings.yml` (full annotated reference in [`appsettings.Example.yml`](appsettings.Example.yml)):

```yaml
Bgp:
  Asn: 65444
  RouterId: 10.0.0.1
  KeepAlive: 60
  HoldTime: 180
  # NextHopIpv6: "2001:db8::1"     # required to advertise IPv6 routes via MP-BGP
  # MaxPrefixesPerPeer: 1000000    # per-peer cap (0 = unlimited)

RipeStat:
  TimeoutSeconds: 180
  RetryAttempts: 2

PrefixSources:                     # Kind: http | asn | file (cached in memory)
  - Kind: http
    Name: ru
    Url: "https://raw.githubusercontent.com/<org>/<repo>/main/ru.txt"
    Timeout: 30
  - Kind: asn
    Name: cloudflare
    Asn: 13335
    Community: "65444:101"
  - Kind: file
    Name: local
    Path: extra.txt
    Community: "65444:100"

DefaultPrefixSource: ru            # served to auto-registered peers
```

- Peers are **not** declared in YAML — manage them via the HTTP API; unknown peers connecting on port 179 are auto-registered and receive `DefaultPrefixSource`.
- Peer state is stored in SQLite at `$BGPLITE_DATA/bgplite.db` (defaults to `./data`).
- Prefix files expect one CIDR per line (`203.0.113.0/24`); blank lines and `#` comments are ignored.

## Management API

Binds to `127.0.0.1:5001` by default (`ApiListen` / `ApiPort`). Keep it behind an authenticated reverse proxy if exposed outside loopback. Peers are keyed by `(ip, asn)` and addressed by opaque `id`.

| Method | Endpoint | Description |
|--------|----------|-------------|
| `GET` | `/api/server` | Server identity and effective settings |
| `GET` | `/api/me` | Caller IP and matching peer records (`?asn=` optional) |
| `POST` | `/api/peers` | Register a peer |
| `GET` / `PUT` / `DELETE` | `/api/peers/{id}` | Inspect, partially update, or delete a peer (tears down active session) |
| `GET` | `/api/peers/{id}/prefixes` | Resolved outbound prefix list (plain text, or `?format=json`; `503` on source failure) |
| `GET` / `POST` | `/api/peers/{id}/sources` | List or add per-peer URL prefix sources |
| `PATCH` / `DELETE` | `/api/peers/{id}/sources/{sourceId}` | Pause/resume (`{"active": bool}`) or remove a user source |
| `GET` | `/api/asn-lists` | Available AS-lists with prefix counts |
| `GET` | `/api/community-scheme` | Configured community tagging scheme |
| `GET` | `/api/sessions` | Active BGP session count |
| `GET` | `/api/routes` | Route counts by community |
| `GET` | `/api/as/{asn}/prefixes` | Prefix count for an ASN (`?count=true`) |

Example:

```bash
curl -X POST http://127.0.0.1:5001/api/peers \
  -H 'Content-Type: application/json' \
  -d '{"ip":"10.0.0.2","asn":65001,"description":"peer-1","lists":["ru"],"customPrefixes":["203.0.113.0/24"]}'
```

## Documentation & Related Projects

- [`ruhex/BGPLite.Protocol`](https://github.com/ruhex/BGPLite.Protocol) — standalone BCL-only BGP-4 protocol library ([NuGet](https://www.nuget.org/packages/BGPLite.Protocol))
- [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) — module layering, DI composition root, and data flow
- [`docs/DESIGN_DECISIONS.md`](docs/DESIGN_DECISIONS.md) — deliberate route-server policy decisions and RFC deviations
- [`docs/RFC_COMPLIANCE.md`](docs/RFC_COMPLIANCE.md) — section-by-section RFC compliance audit
- [`CONTRIBUTING.md`](CONTRIBUTING.md) — branch workflow, commit conventions, and PR checklist

## License

[MIT](LICENSE) © Mikhail Movchan
