# Microsoft Teams Channel Skill — Setup Guide

Everything you need to go from zero — no Azure account, no Teams bot, nothing — to a working
Microsoft Teams bot connected to the netbot agent.

> **Time estimate:** 30–45 minutes on first setup.
> Most of that is waiting for Azure resources to deploy (~2 minutes each).

---

## Azure / Teams Naming vs. netbot Naming

Azure, Teams, and netbot all use different names for the same things. This table is your
cheat sheet — refer back to it when filling in any config file or Azure form.

| What it is | Azure / Teams calls it | netbot calls it | Where to find it |
|---|---|---|---|
| Your bot's unique app ID | **Application (client) ID** | `MSTEAMS_APP_ID` | Azure Portal → App registrations → your app → Overview |
| Your bot's app secret | **Client secret — Value** | `MSTEAMS_APP_PASSWORD` | Azure Portal → App registrations → your app → Certificates & secrets |
| Your Azure Active Directory | **Directory (tenant) ID** | `MSTEAMS_TENANT_ID` | Azure Portal → App registrations → your app → Overview *(single-tenant only)* |
| The Bot Framework relay | **Azure Bot** resource | *(infrastructure — not in .env)* | Azure Portal → your Azure Bot resource |
| The URL Teams POSTs to | **Messaging endpoint** | `/api/messages` on port 3978 | Azure Bot resource → Configuration |
| A Teams channel conversation | A channel thread or chat | `{conversationId}@msteams-ts` | Printed in container logs after first message |
| A 1:1 chat with the bot | Personal chat | `{conversationId}@msteams-ts` | Printed in container logs after first message |

> **Why so many pieces?** Unlike Discord (one Developer Portal, one bot token), Teams requires
> *two* Azure resources working together: an **App Registration** (the identity, giving you App ID
> and password) and an **Azure Bot** resource (the relay service that receives messages from Teams
> and forwards them to your webhook). You set up both once and never touch them again.

---

## How Teams bots work (vs. Discord)

Discord bots open a persistent WebSocket to Discord's servers and receive events in real time.

Teams bots work differently: Microsoft's servers call **your** server over HTTPS whenever a
message is sent. This means:

- Your bot must have a **public HTTPS URL** that Azure can reach. Two options are covered in this
  guide: **ngrok** (easiest for a laptop/no existing infra) and **Traefik** (better if you already
  run a reverse proxy — the URL never changes).
- The bot is "connected" the moment your Express server starts — there is no WebSocket to wait for.
- You will not know the conversation ID (JID) until after the **first message arrives**. This means
  setup is a two-run process: first run to discover the JID, second run to respond.

---

## Architecture

```
You type in Teams
    |
    v
Azure Bot Service  (Microsoft's relay — validates auth, forwards requests)
    |  HTTPS POST to https://<ngrok-or-traefik-host>/api/messages
    v
msteams-ts container  (Express server, port 3978)
    |  writes data/ipc/channels/msteams-ts/inbound/{ts}-{uuid}.json
    v
netbot run loop  (ChannelIpcBridge reads inbound files every 3 seconds)
    |  looks up registered group, calls agent runtime
    v
Agent Runtime  (http://127.0.0.1:5057/run — OpenAI gpt-* model)
    |  returns response text
    v
netbot  (writes data/ipc/channels/msteams-ts/outbound/{ts}-{uuid}.json)
    |
    v
msteams-ts container  (polls outbound folder every 500ms)
    |  calls adapter.continueConversationAsync using stored conversation reference
    v
Azure Bot Service  (delivers reply to Teams)
    |
    v
Teams  (bot reply appears)
```

---

## Part 1: Accounts and tools you need

Before you touch Azure, make sure you have the following.

### 1a. Microsoft account

You need a Microsoft account to use Azure. If you use Outlook, Xbox, OneDrive, or Office 365
you already have one. If not, create one at [account.microsoft.com](https://account.microsoft.com).

### 1b. Azure account

An Azure account is required to create the App Registration and Azure Bot resources.
A **free account** is sufficient — both resources used here are free-tier.

1. Go to [azure.microsoft.com/free](https://azure.microsoft.com/free)
2. Click **Start free** → sign in with your Microsoft account
3. Complete the sign-up (a credit card is required for identity verification — you will not be charged
   for the free-tier resources used here)

### 1c. Microsoft Teams

You need a Teams account to test the bot. Options:

- **Microsoft 365 personal/family** — includes Teams. Sign in at [teams.microsoft.com](https://teams.microsoft.com).
- **Teams free** — go to [teams.microsoft.com](https://teams.microsoft.com) → sign in with a Microsoft account → choose the free plan.
- **Work/school account** — if you have one, use it. Note: work accounts may have admin restrictions on installing custom bots (see Part 8).

Download the Teams desktop app from [teams.microsoft.com/download](https://aka.ms/getteams) or use the web version.

### 1d. HTTPS tunnel or reverse proxy

Teams cannot deliver messages without a **public HTTPS URL** pointing to port 3978 on the machine
running netbot. Choose one option — you only need one.

**Option A — ngrok** *(easiest; good for a laptop or a machine with no existing proxy)*

ngrok creates an HTTPS tunnel from a public URL to your local machine.
The URL changes every time ngrok restarts on the free tier.

1. Create a free account at [ngrok.com](https://ngrok.com)
2. Download ngrok from [ngrok.com/download](https://ngrok.com/download)
3. Extract `ngrok.exe` to somewhere on your PATH (e.g. `C:\Windows\System32\`)
4. Authenticate ngrok — one-time setup:
   ```powershell
   ngrok config add-authtoken <your-auth-token>
   ```
   Your auth token is on the [ngrok dashboard](https://dashboard.ngrok.com/get-started/your-authtoken).
5. Verify:
   ```powershell
   ngrok version
   ```

**Option B — Traefik** *(better for homelab / Proxmox; URL is permanent)*

If you already run Traefik (e.g. on a Proxmox VM), you can expose port 3978 directly through it.
No software to install on the netbot machine — Traefik just needs a routing rule.
Setup details are in Part 4B below; you can skip Part 4A.

### 1e. Docker Desktop

The msteams-ts channel skill runs in a Docker container.

1. Download Docker Desktop from [docker.com/products/docker-desktop](https://www.docker.com/products/docker-desktop/)
2. Install and start it
3. Verify:
   ```powershell
   docker version
   ```

---

## Part 2: Create an Azure App Registration

The App Registration is the identity of your bot. It gives you the App ID and a client secret
(password) that prove to Azure your webhook is the real bot.

1. Go to [portal.azure.com](https://portal.azure.com) and sign in
2. In the search bar at the top, type **App registrations** → click it in the results
3. Click **+ New registration** (top-left of the page)
4. Fill in the form:
   - **Name**: anything you like, e.g. `netbot-teams`
   - **Supported account types**: choose **Accounts in any organizational directory (Any Microsoft Entra ID tenant — Multitenant) and personal Microsoft accounts**
     - This is the recommended option for testing. It allows personal Microsoft accounts and any
       work/school tenant to chat with your bot.
   - **Redirect URI**: leave blank
5. Click **Register**

You land on the **Overview** page for your new app registration. Copy two values now:

- **Application (client) ID** — a GUID like `12345678-abcd-...`. This is your `MSTEAMS_APP_ID`.
- **Directory (tenant) ID** — only needed for single-tenant bots. Leave blank unless you know you
  need it.

**Now create the client secret (password):**

6. In the left sidebar click **Certificates & secrets**
7. Click **+ New client secret**
   - Description: anything (e.g. `netbot-dev`)
   - Expires: **24 months** (or longer if your org allows it)
8. Click **Add**
9. **Copy the Value column immediately.** It looks like a long random string.
   - This is your `MSTEAMS_APP_PASSWORD`.
   - **This is the only time Azure shows you the full value.** If you navigate away without copying it, you must delete it and create a new one.

> Save both values somewhere secure (a password manager is ideal) before continuing.

---

## Part 3: Create an Azure Bot Resource

The Azure Bot resource is the relay service — it authenticates messages from Teams and forwards
them to your webhook URL. Think of it as the "connector" between Microsoft and your container.

1. In the Azure Portal search bar, type **Azure Bot** → select it from results
2. Click **+ Create**
3. Fill in the **Create an Azure Bot** form:
   - **Bot handle**: a globally unique short name, e.g. `netbot-msteams-dev`
     - This becomes the display name users see when searching for your bot in Teams
   - **Subscription**: your Azure subscription
   - **Resource group**: click **Create new** and name it e.g. `netbot-rg`, or use an existing one
   - **Data residency**: Global (default)
   - **Pricing tier**: **F0 (Free)** — this is free forever for low-volume bots
   - **Type of App**: **Multi Tenant** (matches the App Registration you created)
   - **Creation type**: **Use existing app registration**
   - **Microsoft App ID**: paste the Application (client) ID you copied in Part 2
4. Click **Review + Create** → **Create**

Wait about 1–2 minutes for deployment to complete. Click **Go to resource** when it appears.

---

## Part 4: Expose port 3978 publicly

Choose the option that matches your setup. You only need one.

---

### Option A — ngrok

Use this if you are running netbot on a laptop or a machine with no existing reverse proxy.

1. Open a **new terminal** and run:
   ```powershell
   ngrok http 3978
   ```
2. ngrok starts and shows output like:
   ```
   Session Status                online
   Account                       your@email.com (Plan: Free)
   Forwarding                    https://a1b2c3d4.ngrok-free.app -> http://localhost:3978
   Web Interface                 http://127.0.0.1:4040
   ```
3. **Copy the `https://...` forwarding URL** — you will paste it into Azure in Part 5.
4. Leave ngrok running for the entire session.

> **Free tier**: the URL changes every time ngrok restarts. You must update the Azure Bot
> messaging endpoint whenever this happens (see Troubleshooting — "Re-running after ngrok restart").
>
> **Tip**: inspect live request/response traffic at [http://127.0.0.1:4040](http://127.0.0.1:4040)
> — very useful for debugging auth errors.

---

### Option B — Traefik (Proxmox / homelab)

Use this if you already run Traefik as your reverse proxy (e.g. on a Proxmox VM).
The URL is permanent — set it once in Azure and never change it again.

**What Traefik needs to do:**
Route `https://teams.yourdomain.com` → `http://<netbot-host-ip>:3978`.
Port 3978 is already exposed on the host by the `"ports": ["3978:3978"]` entry in `channel.json`.

**Add a dynamic config file** to your Traefik file provider directory
(e.g. `/etc/traefik/dynamic/msteams-ts.yml` on your Traefik host):

```yaml
http:
  routers:
    msteams-ts:
      rule: "Host(`teams.yourdomain.com`)"
      entryPoints:
        - websecure
      tls:
        certResolver: letsencrypt   # or whatever your cert resolver is named
      service: msteams-ts

  services:
    msteams-ts:
      loadBalancer:
        servers:
          - url: "http://192.168.1.x:3978"   # IP of the machine running netbot
```

Traefik picks up dynamic config files without a restart.

> Replace `teams.yourdomain.com` with a subdomain on a domain you control.
> Replace `192.168.1.x` with the LAN IP of the machine running netbot.
> Make sure your domain's DNS has an A record for `teams.yourdomain.com` pointing to your
> public IP, and that your router/firewall forwards port 443 to your Traefik host.

**Your messaging endpoint URL will be:**
```
https://teams.yourdomain.com/api/messages
```

---

## Part 5: Set the Messaging Endpoint

This tells Azure Bot where to send Teams messages.

1. In the Azure Portal, navigate to your Azure Bot resource
2. In the left sidebar, click **Configuration**
3. In the **Messaging endpoint** field, enter your URL from Part 4:

   | Option | Messaging endpoint |
   |---|---|
   | **ngrok** | `https://a1b2c3d4.ngrok-free.app/api/messages` |
   | **Traefik** | `https://teams.yourdomain.com/api/messages` |

   The `/api/messages` path is required — do not change it.
4. Click **Apply**

> **ngrok users**: repeat this step with the new URL every time ngrok restarts.
> **Traefik users**: this is a one-time step — the URL never changes.

---

## Part 6: Connect the Teams Channel

This step enables the Azure Bot to deliver messages via Microsoft Teams specifically.

1. In your Azure Bot resource, click **Channels** in the left sidebar
2. You will see a list of available channels. Find **Microsoft Teams** and click it.
3. On the Teams channel page, click **Apply**
4. Read and agree to the Microsoft Channel Publication Terms → **Apply**

The Teams column in the Channels list will now show a green status icon.

---

## Part 7: Choose a Runtime Credential Path

The bot-container bridge needs one supported runtime credential path to generate replies.

1. Use GitHub Copilot auth:
   ```powershell
   $env:COPILOT_GITHUB_TOKEN = "<github-token>"
   ```
2. Or use a direct BYOK provider credential:
   ```powershell
   $env:OPENAI_API_KEY = "<openai-key>"
   # or: $env:AZURE_OPENAI_API_KEY = "..."
   # or: $env:ANTHROPIC_API_KEY = "..."
   ```
3. Optional: if you want a repeatable local OpenAI-compatible BYOK endpoint for testing, configure and run the local harness:
   ```powershell
   cd x:\Projects\netbot\netbot
   Copy-Item .\functional\runtime-service-openai\.env.example .\functional\runtime-service-openai\.env.local
   notepad .\functional\runtime-service-openai\.env.local
   powershell -ExecutionPolicy Bypass -File .\functional\runtime-service-openai\run.ps1
   ```
   Then set `OPENAI_BASE_URL=http://127.0.0.1:5057/v1` alongside matching BYOK settings.

The local runtime service is optional. Use it only when you want a local OpenAI-compatible test harness.

---

## Part 8: Add the Bot to Teams

Now make the bot findable in Microsoft Teams so you can send it messages.

**Option A — Personal chat (recommended for first-time testing)**

A personal chat is a 1:1 conversation between you and the bot. It works without any admin approval
and is the easiest way to confirm the end-to-end flow.

1. Open Microsoft Teams (desktop app or browser)
2. In the left sidebar, click **Chat** (speech bubble icon)
3. Click the **New chat** button (pencil/compose icon at the top of the chat list)
4. In the **To:** field, start typing your bot's name (the Bot handle from Part 3, e.g. `netbot-msteams-dev`)
5. If the bot does not appear: click the **Search** icon (magnifying glass) in the left rail → search for your bot handle → select it when it appears in results
6. Click **Add** then **Chat** or just open the conversation

> You may see "Outside your organization" — that is expected for multi-tenant bots.
> Click Add anyway.

**Option B — Add to a Team channel**

To add the bot to a team's text channel so it responds to @mentions:

1. In the Teams app, click the **...** (three dots) next to your team name in the left rail
2. Click **Manage team**
3. Click the **Apps** tab
4. Click **More apps** (or the app store icon)
5. Search for your bot handle
6. Click the bot → **Add to a team** → select the channel → **Set up a bot**

> **Bot not appearing in search?** Your Teams organisation may require admin approval for external
> apps. If you are on a personal Microsoft account or a free Teams tenant, the bot should appear
> immediately. Work/school tenants often block custom bots — contact your IT admin or use a
> personal account for testing.

---

## Part 9: Configure .env.local

```powershell
cd x:\Projects\netbot\netbot\functional\llm-msteams-ts
Copy-Item .env.example .env.local
notepad .env.local
```

Fill in these values:

| Variable | What to put | Where it came from |
|---|---|---|
| `MSTEAMS_APP_ID` | Application (client) ID | Part 2 — Azure calls it "Application (client) ID" on the Overview page |
| `MSTEAMS_APP_PASSWORD` | Client secret Value | Part 2 — Azure calls it "Value" under Certificates & secrets |
| `NETBOT_BOT_CONTAINER_IMAGE` | `netbot-bot:local` | The bot image you built for the Copilot runtime |
| `COPILOT_GITHUB_TOKEN` | Valid GitHub token for Copilot runtime, or use one BYOK provider key instead | Same credential you use for the other functional LLM flows |
| `MSTEAMS_TEST_CHANNEL_JID` | *(leave blank for now)* | You will fill this in after the first message — see Part 10 |

Leave `MSTEAMS_APP_TYPE`, `MSTEAMS_TENANT_ID`, and `MSTEAMS_TEST_GROUP_FOLDER` empty for now.

---

## Part 10: First Run — Discover the JID

Unlike Discord (where you can copy a Channel ID before the bot starts), the Teams conversation
ID is only known after a message has arrived. This is a **two-run process**.

### Run 1: Start the bot and send a message

1. Make sure your tunnel is active (ngrok running, or Traefik route live) and the runtime is up (Part 7)
2. Run the functional test:
   ```powershell
   cd x:\Projects\netbot\netbot\functional\llm-msteams-ts
   powershell -ExecutionPolicy Bypass -File .\run.ps1
   ```
   The script builds the container image (first time: ~2 minutes) and starts netbot.
   You will see: **"Ready - send a message in Microsoft Teams to test the agent"**

3. In Teams, send any message to the bot — e.g. just type `hello`
   - **Personal chat**: type in the 1:1 chat you opened in Part 8
   - **Channel**: @mention the bot: `@netbot-msteams-dev hello`

4. Check the container logs:
   ```powershell
   docker logs netbot-channel-msteams-ts
   ```
   You will see a line like:
   ```
   [msteams-ts] Message from Your Name (19:abc123xyz_456@unq.gbl.spaces@msteams-ts): hello
   ```
   The value inside the parentheses is the **JID**.

5. Press `Ctrl+C` to stop the test runner

### What is the JID?

The JID uniquely identifies the Teams conversation to netbot. It is the normalized Teams
conversation ID with `@msteams-ts` appended. Different conversations (personal chat vs.
a specific team channel) have different JIDs.

---

## Part 11: Register the Group

This maps the JID you just discovered to a netbot conversation folder.
This is a one-time step per conversation.

Replace the JID in the command below with the one from your container logs:

```powershell
cd x:\Projects\netbot\netbot
dotnet run --project src/netbot.App -- groups register `
    --jid    "19:abc123xyz_456@unq.gbl.spaces@msteams-ts" `
    --name   "teams-main" `
    --folder "teams-main" `
    --trigger ".*" `
    --requires-trigger false
```

Verify it registered correctly:

```powershell
dotnet run --project src/netbot.App -- groups list
```

You should see your JID in the list. If the list is empty the bot will receive messages
but not pass them to the agent.

Now update `.env.local` — set `MSTEAMS_TEST_CHANNEL_JID` to the JID you copied:

```
MSTEAMS_TEST_CHANNEL_JID=19:abc123xyz_456@unq.gbl.spaces@msteams-ts
```

---

## Part 12: Second Run — Full End-to-End Test

```powershell
cd x:\Projects\netbot\netbot\functional\llm-msteams-ts
powershell -ExecutionPolicy Bypass -File .\run.ps1
```

The script will:
1. Build the `msteams-ts` Docker image (cached — fast this time)
2. Register the group from `MSTEAMS_TEST_CHANNEL_JID` (or skip if already registered)
3. Start netbot with the msteams-ts channel skill
4. Poll until the bot reports `connected`
5. Print **"Ready - send a message in Microsoft Teams to test the agent"**

---

## Part 13: Send a Test Message

In Teams, send a message to the bot in the same conversation you used in Part 10:

- **Personal chat**: type directly in the 1:1 chat
- **Team channel**: `@netbot-msteams-dev what is 2 + 2?`

The agent should reply within a few seconds. If it does not, see Troubleshooting below.

---

## Troubleshooting

| Symptom | Fix |
|---|---|
| Container stays in `starting` state | Run `docker logs netbot-channel-msteams-ts` to see the startup error |
| `bot reported failed state` in run.ps1 | Check `docker logs netbot-channel-msteams-ts` — usually a missing env var |
| **ngrok**: Teams shows no response at all | Check ngrok is still running (`ngrok http 3978`) and the messaging endpoint in Azure matches the current ngrok URL |
| **Traefik**: Teams shows no response at all | Confirm the dynamic config file is loaded (Traefik dashboard → HTTP Routers → `msteams-ts`), DNS resolves, and port 443 is forwarded to Traefik |
| 401 Unauthorized — ngrok inspector or Traefik logs | App ID or password is wrong — recheck `MSTEAMS_APP_ID` and `MSTEAMS_APP_PASSWORD` in `.env.local` |
| 404 Not Found — ngrok inspector or Traefik logs | The container is not running or port 3978 is not exposed — restart run.ps1 |
| Message arrives in container logs but no agent reply | Group is not registered — run `dotnet run --project src/netbot.App -- groups list` and confirm the JID is listed |
| `No stored conversation reference` in container logs | The group JID is registered but the bot has never received an inbound message in that conversation — send one message manually first to seed the reference |
| Agent replies in netbot logs but reply never reaches Teams | **ngrok**: URL changed — update the Azure Bot messaging endpoint and restart run.ps1. **Traefik**: check Traefik is routing correctly and the container is up |
| Bot not appearing in Teams search | Your Teams tenant may block external bots. Try a personal Microsoft account / free Teams tenant, or contact your IT admin |
| `Unauthorized` / 403 from Bot Framework | Client secret expired — create a new one in Azure (App registrations → Certificates & secrets → New client secret), copy the new Value, update `MSTEAMS_APP_PASSWORD` in `.env.local` |
| **ngrok**: session expired (tunnel closed) | Restart ngrok, copy the new HTTPS URL, update Azure Bot → Configuration → Messaging endpoint → Apply |
| **Traefik**: certificate not renewing | Check certResolver logs on Traefik host; ensure port 80 is open for ACME HTTP-01 challenge (or use DNS-01) |
| Runtime health check fails | Start the runtime: `powershell -ExecutionPolicy Bypass -File .\functional\runtime-service-openai\run.ps1` |
| `OPENAI_API_KEY` error | Check your key in `functional\runtime-service-openai\.env.local` and confirm the key has credits |
| Wrong conversation is responding | You have two conversations registered to the same folder. Run `groups list` to see all registrations. |

### Checking incoming traffic

**ngrok**: every request Teams sends appears in the ngrok web inspector at
[http://127.0.0.1:4040](http://127.0.0.1:4040). If you see no requests, Teams cannot reach your
machine — check the messaging endpoint URL in Azure. If you see requests with 4xx responses, the
container is running but rejecting them — check credentials.

**Traefik**: check the Traefik dashboard (usually `https://traefik.yourdomain.com`) → HTTP Routers
→ confirm `msteams-ts` is green. Access logs on the Traefik host show each forwarded request.

### Re-running after a ngrok restart (ngrok users only)

Every time ngrok restarts you must:
1. Copy the new `https://...` URL from ngrok output
2. Azure Portal → your Azure Bot resource → **Configuration** → **Messaging endpoint** → paste new URL + `/api/messages` → **Apply**
3. Restart `run.ps1`

Traefik users: the URL never changes — no action needed after restarts.
