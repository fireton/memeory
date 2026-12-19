# Deploy Memeory on a VPS

[Русская версия](deploy-vps.ru.md)

Start with a test channel. You'll need a Linux VPS with Docker Compose, a Telegram bot, your numeric user ID, and the channel ID. Compose starts PostgreSQL with pgvector alongside the bot.

## 1. Get the repository

Clone the repository on the VPS. Give the VPS access on GitHub if the repository is private. If Memeory is already cloned, use that directory.

```sh
docker compose version
free -h
df -h .

git clone git@github.com:fireton/memeory.git ~/memeory
cd ~/memeory
mkdir -p .local/exports
```

## 2. Configure Telegram and secrets

Create a bot through `@BotFather` and add it to the test channel with access to posts and updates. The bot gets updates by polling Telegram over outbound HTTPS.

Create a private `.env` file on the VPS.

```sh
install -m 600 .env.example .env
openssl rand -hex 32
nano .env
```

Use `install` only on first setup. Keep the existing `.env` when updating. Put the generated password in `MEMEORY_POSTGRES_PASSWORD`.

| Variable | Value |
| --- | --- |
| `MEMEORY_POSTGRES_PASSWORD` | Your generated PostgreSQL password |
| `Telegram__BotToken` | Token from BotFather |
| `Telegram__AllowedUserId` | Your numeric Telegram user ID |
| `Telegram__MainChannelId` | Test channel ID starting with `-100` |
| `Telegram__BufferChannelId` | Leave blank if you don't use a buffer channel |
| `OpenAI__ApiKey` | Can be left blank for the first startup |
| `Indexing__Enabled` | `false` for the first startup |

Send `/start` to [@userinfobot](https://t.me/userinfobot) to find your user ID. To find the channel ID, choose **Channel** or **My Channel** from the bot’s menu and select the channel. Copy the full ID starting with `-100`.

If the channel is unavailable in the picker or you'd prefer to use your own bot, send it `/start` in a private chat and publish a test post in the channel before starting the containers. The command below calls `getUpdates` from the VPS and prints only the IDs. It expects the raw BotFather token in the `Telegram__BotToken=...` line of `.env`.

```sh
python3 - <<'PY'
import json
from pathlib import Path
from urllib.request import urlopen

token = next(line.partition('=')[2].strip()
             for line in Path('.env').read_text().splitlines()
             if line.startswith('Telegram__BotToken='))
try:
    with urlopen(f'https://api.telegram.org/bot{token}/getUpdates', timeout=15) as r:
        updates = json.load(r)['result']
except Exception:
    raise SystemExit('Could not fetch updates. Check the token, network, and whether another poller or webhook is active.')
for update in updates:
    msg = update.get('message', {})
    post = update.get('channel_post', {})
    if msg.get('chat', {}).get('type') == 'private':
        print('Telegram__AllowedUserId:', msg['from']['id'])
    if post.get('chat', {}).get('type') == 'channel':
        print('Telegram__MainChannelId:', post['chat']['id'])
PY
```

If the command returns nothing, check the bot's channel access and send another test message. If it prints several IDs, select your own user ID and the intended channel.

## 3. Start and verify

On the VPS, run these commands from `~/memeory`.

```sh
docker compose -f compose.mvp.yaml up -d --build
docker compose -f compose.mvp.yaml ps -a
docker compose -f compose.mvp.yaml logs --tail=80 postgres migrate app
```

Wait for PostgreSQL and the app to report `healthy`. The one-off `migrate` container should exit with code 0. Send the bot `/help` and `/stats` in Telegram. An empty index is expected at this point. Run `docker stats --no-stream` to check memory use.

## 4. Verify indexing

Set `OpenAI__ApiKey` in `.env` and enable `Indexing__Enabled=true` once the images are cleared for OpenAI processing. Set `OpenAI__VisionModel` to select the model. For the first run, use `gpt-4.1` and its prices from the example configuration.

```sh
docker compose -f compose.mvp.yaml up -d
```

Publish a **new** test image after startup. Check `/stats`, then search for the image in the bot's private chat using its text and description. Try copying and manually forwarding the image to another chat.

## 5. Import channel history

On your computer, open the channel in Telegram Desktop. Open the `⋯` menu and choose **Export chat history**. Include **Photos**, and include **Files** if any images were sent as documents. Select **JSON** and the desired date range. Telegram exports the history and downloads the media. [Telegram's export guide](https://telegram.org/blog/export-and-more)

Find the directory containing `result.json`. Copy **the entire directory** including its image subdirectories. Keep the original names so the relative paths in the JSON still resolve. If your export is called `ChatExport_2026-12-18`, run this from your computer:

```sh
scp -r "$HOME/Downloads/ChatExport_2026-12-18" USER@VPS:~/memeory/.local/exports/
```

Substitute the actual path, username, and VPS address. On the VPS, run a dry run from the Memeory directory. The app finds a single `result.json` inside the export directory and uses the ID in `Telegram__MainChannelId`. If you started with a test channel, add the bot to the main channel, update the ID in `.env`, and apply it with `docker compose -f compose.mvp.yaml up -d app`.

```sh
docker compose -f compose.mvp.yaml run --rm app import --dry-run
docker compose -f compose.mvp.yaml run --rm app import
```

For multiple archives or the buffer channel, pass the file, ID, and scope explicitly, for example `import --export /import/Buffer/result.json --channel-id -1001234567890 --scope buffer`.

Check the image count in the dry run before queuing jobs with the second command. The bot indexes until it reaches the estimated daily budget set by `Indexing__MaxEstimatedCostUsd` and resumes after midnight UTC. If the OpenAI balance runs out, jobs remain `Pending` and `/stats` shows why. After you top up the balance, the bot resumes at the next OpenAI check. Reimporting with the same pipeline version skips known posts.

## Stop or update

Run these commands from the installation directory to update:

```sh
git pull --ff-only
docker compose -f compose.mvp.yaml up -d --build
```

A regular `docker compose -f compose.mvp.yaml down` preserves the PostgreSQL volume. The `--volumes` option deletes it. Keep the database password and `.env` when updating.
