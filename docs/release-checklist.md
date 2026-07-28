# netbot Release Checklist

Use this checklist when cutting a packaged Docker/image release with `scripts/deploy.ps1`. This is the compose/image deployment path, not the local-public operator stack described in `docs/local-development.md`.

Complete every step in order. Steps marked **[local]** are done on the build machine; steps marked **[server]** on the target host.

---

## 1. Pre-flight [local]

- [ ] All tests green: `dotnet test` — 0 failures
- [ ] Operator validation complete for the current slice: run the relevant flow from `docs/functional-tests.md` when runtime, channel, or control-plane behavior changed
- [ ] Working tree is clean: `git status` shows nothing uncommitted
- [ ] You are on the `main` branch and it is up-to-date with origin

## 2. Tag the release [local]

```powershell
# Replace YYYY.MM.DD with today; append -r2, -r3 for same-day re-releases.
git tag v2026.02.19
git push origin v2026.02.19
```

> `scripts/version.ps1` automatically derives `2026.02.19` from the annotated tag.
> Use `-r2`, `-r3` etc. for multiple releases on the same day.

## 3. Build and push [local]

```powershell
# Requires NETBOT_REGISTRY to be set (e.g. ghcr.io/yourorg/).
$env:NETBOT_REGISTRY = "ghcr.io/yourorg/"
docker login ghcr.io

scripts/deploy.ps1 -Env prod -Push
```

After completion, verify `dist/version.txt` and `dist/docker-compose.yml` are populated.

For a local-only build without pushing (e.g. when deploying via SCP):

```powershell
scripts/deploy.ps1
# dist/docker-compose.yml is ready to SCP to the server.
```

## 4. Transfer compose to server [local → server]

```powershell
# Adjust the target path to match your server.
scp dist/docker-compose.yml user@server:/opt/netbot/docker-compose.yml
```

Or if using a registry, the server can pull directly (see step 5).

## 5. Deploy on server [server]

```bash
cd /opt/netbot

# Pull updated images (registry deploy).
docker compose pull

# Restart the service (zero-downtime if using depends_on health checks).
docker compose up -d

# Verify all containers are healthy.
docker compose ps
```

## 6. Health check [server]

```bash
# Wait up to 30 s for the health endpoint.
for i in $(seq 1 6); do
  curl -sf http://localhost:5057/health && echo " OK" && break
  echo " waiting..."; sleep 5
done

# Check status.
docker exec $(docker compose ps -q netbot) /opt/netbot/netbot status
```

Expected output: `Chats: N / Registered groups: N / Sessions: N / Due tasks: N`

If you also maintain a local-public operator host, separately verify that shape with `scripts/restart-local-public.ps1` and confirm the API and web health endpoints described in `docs/local-development.md`.

## 7. Smoke test [server]

```bash
# Confirm the registered groups are still present.
docker exec $(docker compose ps -q netbot) /opt/netbot/netbot groups list
```

## 8. Rollback procedure [server]

If the new version is unhealthy, roll back in under a minute:

```bash
# Edit docker-compose.yml to pin the previous version tag, then:
docker compose pull
docker compose up -d
```

Or if you kept the previous image locally:

```bash
docker compose down
# Restore previous docker-compose.yml from backup.
docker compose up -d
```

## 9. Post-deploy [local]

- [ ] Tag the `latest` release in GitHub Releases (copy `CHANGELOG.md` entry)
- [ ] Update `dist/version.txt` in the repo if committing release artifacts

---

## Quick reference — version scheme

| Format | Meaning |
|---|---|
| `2026.02.19` | First (and only) release on that day |
| `2026.02.19-r2` | Second release same day |
| `2026.02.19-dev` | Dirty / untagged working tree — never deploy |

Tag format in git: `v2026.02.19` (with `v` prefix). Docker tags omit the `v`.
