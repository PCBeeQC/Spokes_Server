<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://spokes.sh/LogoWithTextWhite.png" />
    <source media="(prefers-color-scheme: light)" srcset="https://spokes.sh/LogoWithText.png" />
    <img src="https://spokes.sh/LogoWithText.png" alt="Spokes" width="240" />
  </picture>
</p>

<p align="center">
  <strong>The self-hosted Discord alternative for friends and family.</strong><br />
  Text channels, drop-in voice and video, photo albums, and official iOS and Android apps in a single Docker container.
</p>

<p align="center">
  <a href="https://demo.spokes.sh">Live Demo</a> &bull;
  <a href="https://spokes.sh">Website</a> &bull;
  <a href="https://spokes.sh/introduction/">Documentation</a> &bull;
  <a href="https://spokes.sh/compare/">Compare Alternatives</a> &bull;
  <a href="https://spokes.sh/pricing/">Pricing</a> &bull;
  <a href="https://spokes.sh/blog/">Blog</a> &bull;
  <a href="https://forum.spokes.sh">Forum</a>
</p>

<p align="center">
  <img src="https://spokes.sh/hero-bg.jpg" alt="Spokes Desktop and Mobile UI" width="900" />
</p>


## What is Spokes?

Spokes is a self-hosted Discord alternative for friends, families, and small teams. It is built to be easy to host on your own hardware and to keep friction as low as possible for the people using it every day.

Most self-hosted chat platforms either take 4 to 6 containers to get voice working, or fall short on phones because Apple and Google require private developer signing keys for push notifications. Spokes handles those parts out of the box:

- **One Docker container, no external database.** The chat server, embedded LiveKit voice/video server, built-in Casdoor OIDC identity provider, and file-based JSON storage all run in a single container. Backing up or moving your server is copying one `/data` folder.
- **Official mobile apps with working push notifications.** Friends and family can install Spokes straight from the [App Store](https://apps.apple.com/us/app/spokes/id6763387907) or [Google Play](https://play.google.com/store/apps/details?id=com.pcbee.spokes) and get reliable notifications through the Spokes Push Relay. Your server encrypts notification payloads locally before sending them, and the phone decrypts them on arrival, so neither the relay nor Apple or Google can read them. Standard Web Push and encrypted Android UnifiedPush are also supported.
- **Simple channel encryption ([Secure Chat](https://spokes.sh/features/secure-chat/)).** Sensitive channels, DMs, attachments, and linked albums can be protected with a separate user-chosen Vault Password that unlocks a personal key vault. Messages stay unreadable on disk to a curious admin or leaked backup.
- **Flat per-server pricing, never per-user.** The server is free to self-host forever with unlimited users. Only features that require external relay infrastructure (such as native mobile push notifications, Zero-Config Social Sign-In, and mobile join links) require an optional [Spokes Pass](https://spokes.sh/pricing/).

If you want to see if Spokes fits your needs, you can try the [comparison tool](https://spokes.sh/compare/) on our website.

## What's Included

**Chat, Silos, Media & Group Tools**
- Discord-style server layout with categories, text channels, private DMs, group chats, reactions, replies, polls, and built-in GIF support.
- [Silos](https://spokes.sh/administration/silos-and-privacy/) for hosting multiple separate groups (such as family, gaming friends, and a local club) on one server with configurable privacy walls (from cross-silo sharing to full isolation) and delegated Silo Managers.
- Shared [photo albums](https://spokes.sh/features/photo-albums/) (including guest QR event upload links and TV slideshows), a built-in [group event calendar](https://spokes.sh/features/event-calendar/) with RSVPs, and privacy-first [Home Safe](https://spokes.sh/features/home-safe/) arrival check-ins on mobile without sending GPS coordinates to your server.
- Per-user display language preferences across [18 supported languages](https://spokes.sh/features/user-settings-and-localization/).

**Voice, Video & Physical Rooms**
- Persistent drop-in [voice and video rooms](https://spokes.sh/features/voice-and-video/) plus screen sharing, standalone [Meetings](https://spokes.sh/features/meetings/), and browser-based [guest invite links](https://spokes.sh/administration/external-sharing-and-guest-links/) with optional passcodes and Waiting Rooms, all powered by an embedded LiveKit server.
- Built-in local noise cancellation.
- [Physical Rooms](https://spokes.sh/features/physical-rooms/) for two or more people in the same physical room: removes cross-microphone echo and bleed, and sets up a direct LAN voice link (typically under 20 ms latency on the desktop client).

**Bots & Webhooks**
- Built-in [Bots and Webhooks](https://spokes.sh/administration/bots-and-webhooks/) for unencrypted channels (disabled by default): incoming webhooks with drop-in Discord, Slack, and GitHub/Gitea URLs, plus HMAC-signed outgoing event webhooks with built-in SSRF protection and an optional allowlist for LAN and Docker targets like n8n or Home Assistant.
- Interactive bots through a scoped Matrix Bot API (`/_matrix/client/v3` for existing bots like Home Assistant, n8n, or Arr-Bot) and the [Native Spokes Bot API](https://spokes.sh/reference/native-bot-api/) (REST + real-time SSE).

**Clients, Sign-In & Hosting**
- Official [iOS](https://apps.apple.com/us/app/spokes/id6763387907) and [Android](https://play.google.com/store/apps/details?id=com.pcbee.spokes) apps (plus direct Android APK), native Windows, macOS, and Linux [desktop apps](https://spokes.sh/download/), and Web/PWA.
- Flexible sign-in: uses the bundled Casdoor OIDC provider out of the box, connects to your existing OIDC provider (Authentik, Authelia, Keycloak, Pocket ID), or enables optional [Zero-Config Social Sign-In](https://spokes.sh/administration/social-sign-in/) (Google, Apple, Facebook, Discord, and Microsoft) with invite-link or passcode gating, admin approval, and optional Cloudflare Turnstile protection.
- Runs on a 1 GB RAM VPS, mini PC, or NAS (adjustable chat memory cache from 10 MB to 5,000 MB, default 500 MB), with built-in scheduled encrypted backups to Local/NAS, S3, GitHub, WebDAV, SFTP, or Google Drive.

## What Spokes is NOT

Every self-hosted chat platform makes trade-offs. Spokes is probably not the right fit if you need:

- **OSI open-source licensing or community PRs.** Spokes is source-available under [BSL 1.1](https://github.com/PCBeeQC/Spokes_Server/blob/main/LICENSE.md) (converting to Apache 2.0 after 4 years) so you can inspect, audit, and build the code yourself, but it does not accept external pull requests.
- **Federation across servers.** Each Spokes instance is standalone. If you want federated rooms across independent servers, look at [Matrix + Element](https://spokes.sh/compare/matrix-element/).
- **Full protocol-level per-device E2EE.** Spokes uses TLS in transit, end-to-end encrypted push payloads, and optional at-rest encryption via [Secure Chat](https://spokes.sh/features/secure-chat/).
- **Large public communities or external chat bridges.** Spokes is built for private groups, families, and small teams rather than large open communities. It includes built-in webhooks and bot APIs for unencrypted channels, but it does not include cross-platform chat bridges (like WhatsApp or Telegram) or a plugin marketplace.

## Quick Start

Spokes images are published on Docker Hub (`pcbeeqc/spokes:latest`) and GitHub Container Registry (`ghcr.io/pcbeeqc/spokes:latest`).

**Prerequisites:**
- A Linux host, NAS, or VPS (Docker, Unraid, TrueNAS, CasaOS, Portainer, Proxmox, or DigitalOcean)
- A domain name (e.g., `spokes.yourdomain.com`) pointed at your server's public IP
- Ports `80` and `443` (HTTPS reverse proxy), TCP `7881` (LiveKit fallback), and UDP `30000-30007` (LiveKit voice/video) available and forwarded

### Option 1: All-in-One Script (Fresh Linux Server / VPS)

If you do not already run a reverse proxy on the machine, the install script sets up Spokes alongside Caddy (automatic HTTPS) and Watchtower (1-click updates from the UI) inside `/opt/spokes`:

```bash
curl -fsSL https://spokes.sh/install.sh | sudo bash
cd /opt/spokes
docker compose up -d
```

Make sure to copy the generated `SPOKES_MASTER_PASSWORD` from `/opt/spokes/.env` into your password manager. See the [All-in-One Docker Compose guide](https://spokes.sh/deployments/docker/docker-compose-all-in-one/) for details.

### Option 2: Manual Docker Compose (Behind Your Own Reverse Proxy)

If you already run Nginx Proxy Manager, Caddy, Traefik, Apache, or Cloudflare Tunnels:

```yaml
services:
  spokes:
    image: pcbeeqc/spokes:latest
    container_name: spokes_server
    restart: unless-stopped
    ports:
      # Web UI and API
      # IMPORTANT FOR PUBLIC VPS USERS: If your reverse proxy runs on this same VPS,
      # change this to "127.0.0.1:8080:8080". Using "8080:8080" binds to 0.0.0.0 and
      # bypasses ufw on Linux, exposing Spokes publicly over plain HTTP.
      # On a home LAN / NAS with a separate reverse proxy machine, "8080:8080" is fine
      # as long as port 8080 is not forwarded on your router.
      - "8080:8080"

      # LiveKit TCP Fallback (must be mapped 1-to-1)
      - "7881:7881"

      # LiveKit UDP Mux Range (must be mapped 1-to-1)
      - "30000-30007:30000-30007/udp"
    volumes:
      # Persistent data storage (JSON data, config, uploads)
      - ./spokes-data:/data
    environment:
      # Required: Back this password up. Needed to restore encrypted backups or migrate /data.
      - SPOKES_MASTER_PASSWORD=YourSecureMasterPasswordHere
```

> **Voice Ports & Master Password:** `7881` and `30000-30007/udp` must be mapped 1-to-1 between host and container. Keep a copy of `SPOKES_MASTER_PASSWORD` in a password manager, as you will need the exact same password to restore `.spkbackup` files or move `/data` to a new machine.

For platform-specific guides (Unraid, TrueNAS, CasaOS, Portainer, Coolify, DigitalOcean, Nginx Proxy Manager, Cloudflare Tunnels), see the [Deployment Documentation](https://spokes.sh/introduction/).

## Licensing & Pricing

Spokes Server is source-available under the [Business Source License 1.1](https://github.com/PCBeeQC/Spokes_Server/blob/main/LICENSE.md), converting to Apache 2.0 four years after each release.

- **Free self-hosted server forever:** Unlimited users, unlimited channels, silos, bots & webhooks, desktop and mobile apps, and every self-hosted server feature are free to run on your own hardware.
- **Free Web Push and UnifiedPush:** Browser and desktop PWA notifications are built into the server with no relay required. The Android app also supports encrypted UnifiedPush (such as ntfy or Sunup).
- **2-month free trial:** Every new server deployment includes a 2-month Spokes Pass free trial with no credit card required.
- **Optional [Spokes Pass](https://spokes.sh/pricing/):** One flat pass covers your entire server and pays for the external relay infrastructure (native mobile push notifications, Zero-Config Social Sign-In, `join.spokes.sh` mobile join links, Google Cast, and connecting new Google Drive backups):
  - **1-Year Pass:** $45 per server
  - **2-Year Pass:** $70 per server
  - **Lifetime Pass:** $385 per server
- **100% upgrade credit toward Lifetime:** 100% of every 1-Year and 2-Year Pass you buy counts toward a Lifetime Pass if you decide to upgrade later, so there is no penalty for starting small.

## Building from Source, Issues & Security

You are welcome to inspect the source code and build Spokes yourself:

```bash
# Prerequisites: .NET 9 SDK
dotnet restore Spokes_Server/Spokes_Server.csproj
dotnet build Spokes_Server/Spokes_Server.csproj -c Release

# Or build the Docker image (app + LiveKit + Casdoor)
docker build -t spokes-server .
```

- **Bug reports & feedback:** Spokes does not accept external pull requests, but bug reports and discussions are welcome via the [Forum](https://forum.spokes.sh). See [CONTRIBUTING.md](https://github.com/PCBeeQC/Spokes_Server/blob/main/CONTRIBUTING.md).
- **Security vulnerabilities:** Do **not** open a public issue. Email `security@spokes.sh` following [SECURITY.md](https://github.com/PCBeeQC/Spokes_Server/blob/main/SECURITY.md).

## Links

- [Website](https://spokes.sh)
- [Live Demo](https://demo.spokes.sh)
- [Documentation](https://spokes.sh/introduction/)
- [Download Clients](https://spokes.sh/download/)
- [Blog](https://spokes.sh/blog/)
- [Forum](https://forum.spokes.sh)
- [Release Notes](https://spokes.sh/releases/)
- [Self-Hosted Discord Alternatives Compared](https://spokes.sh/compare/)
- [Spokes vs. Matrix + Element](https://spokes.sh/compare/matrix-element/)
- [Spokes vs. Mattermost, Rocket.Chat & Zulip](https://spokes.sh/compare/mattermost-rocketchat/)
- [Spokes vs. Stoat (Revolt) & Fluxer](https://spokes.sh/compare/stoat-revolt/)
