# Memeory

[Русская версия](README.ru.md)

Memeory is a personal Telegram bot for finding memes in your own channel. Use it when you remember an image or a line of text but have lost the original post, or when you need a meme to reply to someone.

Send the bot a private message to search.

- `girl with a mug by the window` searches by what's in the image.
- `"hotfix"` looks for that exact word in the text on the image.
- `when you fix one bug and three more appear` searches for a meme that fits the situation.

The bot sends matching images you can forward to another chat. It groups multiple results into an album when the files are available.

Memeory imports older memes from a Telegram Desktop JSON export and updates the index when posts are added or edited. It analyzes images, reads the text on them, and searches by meaning and by words. Only the owner can use the bot, and the original posts stay in the channel. Text search keeps working when OpenAI is unavailable.

## Prerequisites

Run Memeory **locally with Docker** or **on a VPS**. Both use the same command. A VPS is convenient for keeping the bot online around the clock. A local bot is available while your computer is on, online, and running the containers.

- **Docker with Compose v2** (`docker compose`). Use Docker Desktop on macOS or Windows, or Docker Engine with the Compose plugin on Linux. Compose starts PostgreSQL with pgvector, and the bot image includes .NET.
- **A Telegram bot and a meme channel.** You'll need the token from `@BotFather`, your numeric user ID, and the channel ID. Add the bot to the channel so it receives new posts.
- **Outbound HTTPS from the container.** Memeory fetches updates from Telegram through long polling and connects to OpenAI for indexing and semantic search.
- **An OpenAI API key and active billing** for image analysis and semantic search. You can search previously indexed image text without a key.

To import older posts, export the channel as JSON with photos from Telegram Desktop.

## Set up Memeory

Follow these steps on the machine where the bot will run. See the [VPS deployment guide](docs/deploy-vps.md) for a server walkthrough.

1. Create a bot through `@BotFather` and add it to your main channel. Repeat for the optional buffer channel. The bot needs to receive posts and updates. If Telegram requires administrator status, leave posting, editing, and deletion permissions disabled.
2. Copy `.env.example` to `.env`. Generate a PostgreSQL password with `openssl rand -hex 32` and set `MEMEORY_POSTGRES_PASSWORD`. Compose creates the `memeory` database in a dedicated PostgreSQL container with pgvector. The database port is available inside the Compose network. Keep the password with your settings. PostgreSQL applies it when it initializes the volume.
3. Set `Telegram__BotToken`, `Telegram__AllowedUserId` (your numeric user ID), `Telegram__MainChannelId`, and optionally `Telegram__BufferChannelId`. Channel IDs look like `-100…`. Create `.local/exports/` or set `MEMEORY_EXPORT_DIR` to an absolute path. The container mounts this directory read-only.
4. Set `OpenAI__ApiKey` for semantic search and indexing. **Set `OpenAI__VisionModel` to change the image analysis model.** The default is `gpt-4.1`. For a different model, set its prices in `Lab__VisionInputPerMillion` and `Lab__VisionOutputPerMillion`. The model must support images and Structured Outputs. Each index entry records the model used. New jobs use the current model, and reindexing refreshes existing vectors.
5. Set `Indexing__Enabled=true` when the selected channels are cleared for API processing. Set the estimated daily budget with `Indexing__MaxEstimatedCostUsd`. PostgreSQL tracks spending for indexing and search. The bot works through the queue until it reaches the budget and resumes after midnight UTC. An in-flight request can exceed the estimate. If OpenAI reports an exhausted balance or quota, jobs stay queued, the bot explains why in `/stats` and in search replies, and it retries at most once a minute. Exact text search, keyword search, and cached vectors remain available.

To find your user ID, send `/start` to [@userinfobot](https://t.me/userinfobot). For a channel ID, choose **Channel** or **My Channel** from its menu, then pick the channel. Use the full ID starting with `-100` in `.env`. If the channel is unavailable in the picker, [get its ID through your own bot](docs/deploy-vps.md#2-configure-telegram-and-secrets).

```sh
docker compose -f compose.mvp.yaml up -d --build
```

Compose waits for PostgreSQL and the migrations before starting the bot. The `pgdata` volume survives a regular `docker compose down`. The `health` command checks the database connection and search schema. On startup, the bot checks access to the configured channels. Run one poller per bot token. Use `/stats` to see the queue, spending for the current UTC day, and the remaining daily budget. After a restart, unfinished jobs can be picked up again when their leases expire.

### Environment variables

The values below come from `.env.example` and the Compose configuration. Use a dot for decimals. After editing bot settings, apply them with `docker compose -f compose.mvp.yaml up -d app`.

| Variable | Default | What it controls |
| --- | --- | --- |
| `Telegram__BotToken` | Empty, required | Token from `@BotFather` |
| `Telegram__AllowedUserId` | Empty, required | Numeric ID of the only user who can search and run commands |
| `Telegram__MainChannelId` | Empty, required | Main meme channel ID, starting with `-100` |
| `Telegram__BufferChannelId` | Empty | Optional second channel ID |
| `OpenAI__ApiKey` | Empty | API key for image analysis and semantic search |
| `OpenAI__VisionModel` | `gpt-4.1` | Model used to analyze images during indexing |
| `Lab__VisionInputPerMillion` | `2.00` | Estimated price in USD per million input tokens for image analysis |
| `Lab__VisionOutputPerMillion` | `8.00` | Estimated price in USD per million output tokens for image analysis |
| `OpenAI__EmbeddingModel` | `text-embedding-3-small` | The embedding model is currently fixed in code |
| `OpenAI__EmbeddingDimensions` | `1536` | The embedding dimensions are currently fixed in code |
| `Indexing__Enabled` | `false` | Set `true` to process jobs in the indexing queue |
| `Indexing__MaxEstimatedCostUsd` | `2` | Estimated daily budget in USD for indexing and search, reset at midnight UTC |
| `Search__MinLexicalCoverage` | `0.60` | Minimum share of significant query words that must match in regular search |
| `Search__MinCosineSimilarity` | `0.35` | Minimum cosine similarity for semantic candidates in regular search |
| `Search__MinTopResultGap` | `0` | Minimum cosine gap required to show just the top image. `0` disables this option |
| `MEMEORY_POSTGRES_PASSWORD` | Empty, required | Password used when Compose first initializes the PostgreSQL volume |
| `Storage__StagingPath` | `/data/staging` | Temporary media directory inside the app container. Keep it on the staging volume |
| `MEMEORY_EXPORT_DIR` | `./.local/exports` | Host directory that Compose mounts read-only at `/import` |
| `MEMEORY_ENV_FILE` | `.env` | Environment file that Compose loads into the app container |

### Import channel history

In Telegram Desktop, open the channel and choose **Export chat history** from the `⋯` menu. Select JSON and photos. Put the entire exported folder under `.local/exports/` on the machine running the bot and keep its directory structure. See the [VPS transfer example](docs/deploy-vps.md#5-import-channel-history).

Run the import from the Memeory directory. It looks for a single `result.json` in the export directory and uses the channel ID from `Telegram__MainChannelId`.

```sh
docker compose -f compose.mvp.yaml run --rm app import --dry-run
docker compose -f compose.mvp.yaml run --rm app import
```

For multiple archives or the buffer channel, pass the file, channel ID, and scope explicitly. Example: `import --export /import/Buffer/result.json --channel-id -1001234567890 --scope buffer`.

The dry run checks the archive. The second command queues jobs. The import records channel and post IDs for forwarded posts too. It skips unchanged entries already processed by the same pipeline version. Copies in staging are deleted after successful indexing. Failed or superseded copies may remain. Before cleaning up staging, stop the bot and check the files against active jobs in `memeory.index_jobs`.

## Search in Telegram

Send a query to the bot in a private chat.

| Query | What it does |
| --- | --- |
| `hotfix` | Searches by words and meaning. |
| `"hotfix"` | Looks for that exact word in text recognized on images. |
| `"you are john"` | Looks for the entire sequence of words in the recognized text. |
| `/wide hotfix` | Shows up to ten candidates in the current scope without applying relevance thresholds. |

For an exact phrase, type the words as they appear on the image and enclose the **whole query** in quotes. Search normalizes case, whitespace, and punctuation. The bot reports when the phrase is absent from recognized text. This search uses no query embedding.

A regular search returns up to five images. It matches words and Russian inflections in the recognized text, keywords, original caption, and scene description. Keyword matches must cover at least 60% of the significant query terms. Semantic matches need a cosine similarity of at least 0.35. Set the thresholds with `Search__MinLexicalCoverage` and `Search__MinCosineSimilarity`. If an unquoted multiword query appears verbatim in the normalized image text, the bot returns those exact matches.

To try single-image results, set `Search__MinTopResultGap=0.02` in `.env`. When a regular hybrid search returns multiple images, the bot keeps the first one only if it also leads by cosine similarity, scores at least 0.35, and beats the next closest indexed image in the selected scope by the configured gap. The comparison includes images below the semantic threshold. `/wide`, quoted searches, and exact multiword matches retain their normal results.

The bot groups results in an album if the files are available and the channel allows forwarding. Keep the export under `.local/exports/` for archived memes. If an album is unavailable, the bot copies images individually. If copying is unavailable, it sends a description and a link. Forward the images using Telegram's built-in controls.

- `/score #3 query` checks the third image in the most recent album. For an earlier album, send the command as a reply to it. For a single image, reply with `/score query`. The bot shows the indexed description, similarity, matching words, and rank. You can also specify the original post link or its numeric ID.
- `/scope main|buffer|all` sets the search scope. `/stats` shows indexing progress and spending.
- To remove a meme from search, send `/remove #1` to select the first image in the latest album. To choose from an earlier album, reply to it with `/remove #1`. For a single result, reply with `/remove`. You can also use `/remove link`. The bot shows the selected image when available and asks for confirmation. Confirm within five minutes.
- `/reindex link` queues a post with a saved Telegram file ID. To refresh an archived meme, [reindex it from the command line](#reindex-one-meme).

## Maintenance

### Reindex one meme

From the Memeory directory, run the command below with the relevant post ID. This example queues post `126` from the main channel.

```sh
docker compose -f compose.mvp.yaml exec app dotnet MemeSearch.dll reindex 126
```

You can also pass a private post link such as `https://t.me/c/1234567890/126` for either configured channel. For an archived meme, keep `result.json` and the original image in the export directory. The command queues one post even if the prompt version is unchanged. The bot processes it with the current model and prompt within the daily budget. Check progress with `/stats`.

Telegram stores unread updates for up to 24 hours. After a longer outage, import a fresh export. Ordinary post deletions may generate no update for the bot. Use `/remove` to remove such posts from search.

To make a backup, stop the service, save a database dump with `pg_dump -Fc`, and preserve the staging volume if it holds unfinished jobs. To restore, prepare PostgreSQL with the same pgvector version, restore the dump and volume, then start the service. Telegram integration and forwarding behavior still need testing with a test bot.
