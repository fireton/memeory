# Memeory search evaluation

[Русская версия](evaluation.ru.md) · [Architecture](architecture.md)

## Run the lab on macOS or Linux

Install .NET 10, Docker with Compose, and OpenSSL. Port 55432 must be free. Run these commands from the repository root. The demo runs without API keys or a subscription.

```sh
sh scripts/start-lab.sh
dotnet build
MEMEORY_TEST_DB=1 dotnet test --no-build
dotnet run --project src/MemeSearch --no-build -- demo
```

The script creates a local password in `.local/postgres-password` and starts PostgreSQL with pgvector on 127.0.0.1:55432. The CLI connects to the local `memeory_eval` database. The sample table lasts for the session. Run `docker compose down` to stop the lab. Keep the password while you use the same volume. Set `MEMEORY_TEST_DB=1` to include the PostgreSQL tests.

## Read the results

The prompt asks the model to preserve the original script. For word search, the lab corrects a single Latin letter from `acdeopxy` inside Russian words of at least three characters. For example, it matches `dостойная` with «достойная». This heuristic can affect intentionally mixed scripts. The original transcript, embedding inputs, and OCR evaluation preserve the differences between scripts.

The [demo](../eval/demo.json) contains 24 synthetic entries with prepared descriptions. The first four queries come from the [coffee example](../eval/coffee.json). The demo uses word hashing for its vectors and exercises retrieval mechanics independently of model quality.

| Variant | Candidate sources |
| --- | --- |
| A | A combined vector of the description, recognized text, meaning, use cases, keywords, and caption |
| B | A plus word search across recognized text, keywords, and caption |
| C | B plus a separate vector for recognized text and its keywords |

Console ranks start at one. A dash indicates an absent target. In B and C, exact phrases take priority, and the remaining lists are combined using RRF with a constant of 60. Compare the first five IDs in each list.

In the first demo, A and B got seven out of seven hits and C got six. The query «кофе» found `coffee` through its keyword. On «обед», an image without text fell from rank one to rank 20 in C. A candidate found in two lists can benefit from both RRF contributions even at low query similarity.

Per-image analysis files numbered from zero and `report.json` are saved under `.local/reports/<mode>-<UTC timestamp>/`. The `cases` field follows query order. Each `result` contains the candidates, ranked lists, cache status, and timings. The `warm` field shows the repeated query. SQL and embedding requests can run concurrently. The `vectorBytes` field counts column data bytes before storage overhead.

For queries with `expectedIds`, a hit means that at least one expected ID appears in the top five. Review `relevantIds` cases manually. If the API fails and the query embedding is absent from cache, the lab returns lexical results and excludes the case from the comparison. The cache holds up to 128 vectors for ten minutes.

## Run with the OpenAI API

This mode incurs API charges. Use only images, captions, and queries approved for API processing. Each run processes the whole set again. One JPEG is enough for an initial check.

1. Create `.local/images/`, add JPEGs of up to 10 MB, and copy the [sample manifest](../eval/manifest.example.json) to `.local/manifest.json`. Use bare filenames. A run can include up to 30 images and 100 queries. The default `scope` is `main`. Images can also use `buffer`, and queries can use `buffer` or `all`.
2. Set the expected text and keywords in `expectedVisibleText` and `expectedKeywords`. These fields are used for scoring. Compare `transcriptionMatches`, `missingKeywords`, and `lexicalHit` with the analysis.
3. Set the environment variables from [`.env.example`](../.env.example) through the shell or a secrets manager. The CLI reads its environment directly. Set `OpenAI__ApiKey`, `OpenAI__VisionModel` with support for images and Structured Outputs, `Lab__VisionInputPerMillion` and `Lab__VisionOutputPerMillion` in dollars per million tokens, `Indexing__MaxEstimatedCostUsd`, and `Indexing__Enabled=true`. Use a dot as the decimal separator. Set `Indexing__MaxImagesPerRun` to a value below 30 to cap a run further. The lab uses its own database and needs only the OpenAI settings.
4. Check the [API pricing](https://developers.openai.com/api/docs/pricing). The lab uses `text-embedding-3-small` with 1,536 dimensions and estimates its cost at USD 0.02 per million input tokens. It checks accrued spending before each subsequent request. The last request can exceed the estimate.
5. Run `dotnet run --project src/MemeSearch --no-build -- live --allow-paid-api`. The report shows indexing and search costs separately. Stopping during indexing preserves the analyses already saved. The complete report is written at the end.
