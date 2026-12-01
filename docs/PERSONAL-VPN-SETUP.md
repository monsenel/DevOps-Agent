# Personal Workstation + VPN + External Uptime Setup

This guide describes how to run **DevOps Agent** permanently on a personal Linux workstation behind a VPN, keep secrets and backups intact, avoid false outage alerts when your VPN disconnects, and pair it with an independent 24/7 HTTP uptime check.

---

## 1. Workstation deployment (loopback-only by default)

In `docker-compose.yml`, the web UI port binds to loopback by default (`${DVA_BIND_ADDRESS:-127.0.0.1}:8080:8080`), so the control panel is never exposed accidentally on your LAN or public interfaces.

1. Prepare directories and strict SSH key permissions:

   ```bash
   mkdir -p data keys
   chmod 700 keys
   cp .env.example .env
   ```

2. Configure `.env`:
   - Set `ADMIN_USER` to your username.
   - Set `ADMIN_PASSWORD_HASH` (preferred for permanent installs; or set `ADMIN_PASSWORD` for initial local setup and let the app hash it on startup).
   - Set `DVA_UID` and `DVA_GID` to match the numeric `id -u` and `id -g` of the host user who owns `./data`.
   - Keep `DVA_BIND_ADDRESS=127.0.0.1` (only override it if you explicitly terminate TLS in front of it on a private interface).

3. Place SSH private keys in `./keys` (mounted read-only at `/keys` inside the container) and lock down file permissions:

   ```bash
   chmod 600 keys/*
   ```

   If you maintain a pinned `known_hosts` file, place it at `./keys/known_hosts` (`chmod 644 keys/known_hosts`). Otherwise, DevOps Agent trusts host keys on first use (TOFU) and stores them in `./data/known_hosts`.

4. Start DevOps Agent permanently in the background:

   ```bash
   docker compose up -d --build
   ```

   Open [http://127.0.0.1:8080](http://127.0.0.1:8080). Container health is exposed anonymously at `http://127.0.0.1:8080/healthz`.

---

## 2. Backups: SQLite database + Data Protection keys together

DevOps Agent stores everything under `./data`:

- `./data/devops-agent.db` — servers, topology snapshots, metrics, alerts, chat history, and action logs.
- `./data/keys/` — the ASP.NET Core Data Protection key ring used to encrypt stored secrets (LLM API keys, SSH key passphrases, optional sudo passwords, Telegram bot token, ntfy topic/token).

> **Important:** Always back up `./data/devops-agent.db` and `./data/keys/` **together** in the same backup snapshot. Restoring the SQLite database without the matching `./data/keys/` directory makes previously encrypted secrets unreadable.

Recommended safe SQLite backup (handles WAL cleanly):

```bash
mkdir -p ~/backups/devops-agent
sqlite3 ./data/devops-agent.db ".backup '~/backups/devops-agent/devops-agent.db'"
cp -a ./data/keys ~/backups/devops-agent/keys
```

---

## 3. Working over a personal VPN

DevOps Agent includes three built-in safeguards for workstation + VPN setups:

### TopBar `Watching / Paused` toggle
- Click the **`Watching`** pill in the top bar before disconnecting your VPN, switching networks, or putting the workstation to sleep.
- While **`Paused`**, periodic background SSH polling (metrics, health checks, alert scans, scheduled discovery, and scheduled update scans) is skipped so dead-host backoff counters do not build up and false alerts are avoided.
- Click **`Paused`** again once your VPN is back to resume watching immediately.

### `VPN outage guard` (`Settings › Discovery`)
- Open **Settings › Discovery** and look under **Workstation & VPN watchdog**.
- Keep **Suppress false outage storms when VPN drops** enabled (default: on).
- When 2 or more inventoried servers stop answering with network errors in the same cycle while 0 servers are reachable, DevOps Agent holds individual `server-unreachable` alerts instead of flooding Telegram/ntfy, switches the TopBar pill to **`VPN offline`**, and raises a single `Low` `local-vpn-outage` notice. Once any server becomes reachable again, normal evaluation resumes automatically.

### `Trusted operator & VPN ranges` (`Settings › Execution modes`)
- Open **Settings › Execution modes** and scroll to **Trusted operator & VPN ranges**.
- Enter your VPN gateway IP(s) and private VPN subnet CIDRs (one per line or comma-separated, e.g. `10.8.0.0/24` or your WireGuard/OpenVPN exit IP).
- `block_ip` checks these ranges on both proposal and approval (alongside active operator IPs and inventory hosts), preventing the agent or an approved firewall ban from ever locking you out over the VPN.

---

## 4. Combining with an external 24/7 HTTP uptime check

Because a personal workstation can sleep, reboot, or lose its VPN link, DevOps Agent cannot alert on public downtime while your workstation itself is offline. Pair it with an independent 24/7 HTTP monitor:

### Option A: Remote VPS Uptime Kuma (recommended for public endpoints)
1. Run Uptime Kuma on a small independent VPS (outside your home/workstation network) watching your public HTTPS endpoints (`https://your-domain/healthz`) every 60 seconds.
2. Point Uptime Kuma's alerting to Telegram or ntfy independently of DevOps Agent.
3. Use **Uptime Kuma** as the 24/7 external availability alarm ("is the site down from the internet right now?") and **DevOps Agent** on your workstation as the deep SSH control plane (topology, container logs, disk/memory/CVE diagnostics, and agent-assisted triage).

### Option B: Optional local `uptime` Compose profile
`docker-compose.yml` includes an optional `uptime` profile running `louislam/uptime-kuma:1` bound to `127.0.0.1:3001:3001` with a persistent `uptime-kuma` Docker volume. It is disabled by default and only starts when explicitly requested:

```bash
docker compose --profile uptime up -d
```

Open [http://127.0.0.1:3001](http://127.0.0.1:3001) to configure local HTTP/TCP checks. Combine `--profile ollama` and `--profile uptime` if you also run local Ollama:

```bash
docker compose --profile ollama --profile uptime up -d --build
```
