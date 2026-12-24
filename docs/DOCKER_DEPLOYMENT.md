# Running the public server in Docker

This moves an existing Linux installation (panel under `systemd`, Caddy on the host) into Docker
Compose. Nothing is copied or converted: the containers use the same folders on the host.

| Container | Does | Uses from the host | Published ports |
|---|---|---|---|
| `caddy` | Website and HTTPS | `/var/www/sailwind` (read only) | 80/tcp, 443/tcp, 443/udp |
| `panel` | Web panel, which runs the game server | `/opt/sailwind-panel` | 7777/udp |

The panel has no published port. It is reachable only through Caddy.

## Requirements

- Linux x64 with root access.
- `/opt/sailwind-panel` holding the `SailwindPanel` linux-x64 binary and its `data` folder.
- `/var/www/sailwind` holding the built website.
- DNS records for the site and panel domains pointing at the server.
- A panel owner password already set. `--trust-proxy` needs it.
- `--public-count-origin` needs a panel build that has the public player count. Older builds ignore it.

## 1. Check the current installation

```bash
cat /etc/caddy/Caddyfile
grep -i ServerExecutablePath /opt/sailwind-panel/data/panel.json
```

If the server executable path points outside `/opt/sailwind-panel`, add that folder to the `panel`
volumes under the same path. If your Caddyfile has sites or options that
[`deploy/docker/Caddyfile`](../deploy/docker/Caddyfile) lacks, add them before switching.

## 2. Install Docker

```bash
curl -fsSL https://get.docker.com | sh
docker compose version
```

## 3. Copy the files

From a checkout of this repository on your computer:

```bash
ssh root@SERVER "mkdir -p /opt/sailwind-docker"
scp deploy/docker/compose.yaml deploy/docker/Caddyfile deploy/docker/.env.example root@SERVER:/opt/sailwind-docker/
```

On the server:

```bash
cd /opt/sailwind-docker
cp .env.example .env
nano .env                       # your real domains
docker compose config -q        # prints nothing when the files are valid
docker compose pull             # download images before any downtime
```

## 4. Switch over

The site and game are down for about a minute, plus the time to issue new certificates. Do this while
nobody is playing. Stop the game server in the panel first, then:

```bash
tar -czf /root/sailwind-before-docker.tar.gz -C /opt sailwind-panel
systemctl disable --now sailwind-panel caddy
cd /opt/sailwind-docker
docker compose up -d
docker compose logs --tail=50
```

Open the panel and press **Start**.

## 5. Verify

```bash
docker compose ps
ss -lun | grep 7777
curl -sI https://SITE_DOMAIN | head -1
curl -s -w ' [%{http_code}]\n' https://PANEL_DOMAIN/api/public/captains
```

Replace the two placeholders with your domains. Expect `200` for the site and
`{"captains":0} [200]` from the panel while the game server runs (`503` while it is stopped). Then join
from the game with **Join by address**.

## Rollback

```bash
cd /opt/sailwind-docker && docker compose down
systemctl enable --now sailwind-panel caddy
```

## Day to day

| Task | Command |
|---|---|
| Logs | `docker compose logs -f panel` |
| Restart the panel and game server | `docker compose restart panel` |
| Stop everything | `docker compose down` |
| Update the images | `docker compose pull && docker compose up -d` |
| Update the panel | Replace `/opt/sailwind-panel/SailwindPanel`, then `docker compose restart panel` |
| Update the website | Unpack the new build into `/var/www/sailwind`; no restart needed |

- After a restart of the panel, check that the game server is running and press **Start** if not.
- Ports published by Docker **bypass `ufw`**. Do not add a `ports` entry for 8099.
- The panel's own self-update replaces the binary with a release build. Check that the release has
  the features you use before applying it.
