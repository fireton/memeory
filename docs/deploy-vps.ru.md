# Деплой Memeory на VPS

[English](deploy-vps.md)

Начни с тестового канала. Для запуска нужны Linux VPS с Docker Compose, бот Telegram, числовой ID владельца и ID канала. PostgreSQL с pgvector поднимется в том же проекте Compose.

## 1. Скопировать файлы

Клонируй репозиторий на VPS. Для приватного репозитория серверу нужен доступ к нему на GitHub. Если Memeory уже клонирован, используй этот каталог.

```sh
docker compose version
free -h
df -h .

git clone git@github.com:fireton/memeory.git ~/memeory
cd ~/memeory
mkdir -p .local/exports
```

## 2. Настроить Telegram и секреты

Создай бота через `@BotFather` и добавь его в тестовый канал с доступом к публикациям и обновлениям. Для нового бота вебхук и входящий порт не нужны.

Создай `.env` с доступом только для себя:

```sh
install -m 600 .env.example .env
openssl rand -hex 32
nano .env
```

`install` выше предназначен для первого запуска. При обновлении открой уже существующий `.env` и сохрани его значения. Пароль из OpenSSL укажи в `MEMEORY_POSTGRES_PASSWORD`.

| Переменная | Значение |
| --- | --- |
| `MEMEORY_POSTGRES_PASSWORD` | Сгенерированный пароль PostgreSQL |
| `Telegram__BotToken` | Токен от BotFather |
| `Telegram__AllowedUserId` | Твой числовой ID Telegram |
| `Telegram__MainChannelId` | ID тестового канала вида `-100…` |
| `Telegram__BufferChannelId` | Оставь пустым, если буферный канал не нужен |
| `OpenAI__ApiKey` | На первом запуске можно оставить пустым |
| `Indexing__Enabled` | `false` на первом запуске |

Свой ID можно узнать, отправив `/start` боту [@userinfobot](https://t.me/userinfobot). Для ID канала нажми **Channel** или **My Channel** в меню бота и выбери нужный канал. Скопируй полный ID с `-100` в начале.

Если канала нет в списке или удобнее использовать своего бота, до запуска контейнеров отправь ему `/start` из личного чата и опубликуй пробный пост в тестовом канале. Эта команда на VPS прочитает `getUpdates` и выведет только ID. Она рассчитана на простой токен от BotFather в строке `Telegram__BotToken=...`.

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
    raise SystemExit('Не удалось получить обновления. Проверь токен, сеть и отсутствие другого poller или webhook.')
for update in updates:
    msg = update.get('message', {})
    post = update.get('channel_post', {})
    if msg.get('chat', {}).get('type') == 'private':
        print('Telegram__AllowedUserId:', msg['from']['id'])
    if post.get('chat', {}).get('type') == 'channel':
        print('Telegram__MainChannelId:', post['chat']['id'])
PY
```

Если результата нет, проверь права бота в канале и повтори пробное сообщение. При нескольких ID выбери свой чат и нужный канал.

## 3. Запустить и проверить

Из `~/memeory` на VPS:

```sh
docker compose -f compose.mvp.yaml up -d --build
docker compose -f compose.mvp.yaml ps -a
docker compose -f compose.mvp.yaml logs --tail=80 postgres migrate app
```

Ожидай статус `healthy` у PostgreSQL и приложения. Одноразовый контейнер `migrate` должен завершиться с кодом 0. Затем отправь боту `/help` и `/stats`. Пустой индекс на этом этапе ожидаем. Посмотреть потребление памяти можно через `docker stats --no-stream`.

## 4. Проверить индексацию

Укажи `OpenAI__ApiKey` в `.env` и включи `Indexing__Enabled=true`, когда выбранные материалы можно передать OpenAI. Модель выбирается через `OpenAI__VisionModel`. Для первого запуска оставь `gpt-4.1` и её тарифы из примера.

```sh
docker compose -f compose.mvp.yaml up -d
```

Опубликуй **новую** тестовую картинку после запуска. Проверь `/stats`, затем найди её в личном чате бота по надписи и описанию. Проверь копирование и ручную пересылку картинки в другой чат.

## 5. Импортировать историю

На компьютере открой нужный канал в Telegram Desktop. В меню канала `⋯` выбери **«Экспорт истории чата»**. Включи **«Фотографии»**, а если изображения отправлялись как документы, также **«Файлы»**. Выбери **JSON** и весь нужный период. Telegram сам выгрузит историю и скачает медиа. [Инструкция Telegram](https://telegram.org/blog/export-and-more)

Найди папку, в которой лежит `result.json`. Скопируй **всю папку целиком**, включая подпапки с изображениями. Имена файлов и подпапок сохрани, потому что в JSON записаны относительные пути. Например, если папка называется `ChatExport_2026-12-18`, выполни на компьютере:

```sh
scp -r "$HOME/Downloads/ChatExport_2026-12-18" USER@VPS:~/memeory/.local/exports/
```

Подставь фактический путь к папке, пользователя и адрес VPS. На VPS из каталога Memeory запусти пробный импорт. Приложение само найдёт единственный `result.json` внутри папки экспорта. ID основного канала оно возьмёт из `Telegram__MainChannelId`. Если до этого ты пользовался тестовым каналом, добавь бота в основной канал, укажи его ID в `.env` и примени настройки командой `docker compose -f compose.mvp.yaml up -d app`.

```sh
docker compose -f compose.mvp.yaml run --rm app import --dry-run
docker compose -f compose.mvp.yaml run --rm app import
```

При нескольких архивах или для буферного канала укажи файл, ID и область явно. Например, `import --export /import/Buffer/result.json --channel-id -1001234567890 --scope buffer`.

Сначала сверь количество картинок в dry run. Вторая команда только ставит задачи в очередь. Бот обрабатывает задания до исчерпания дневного оценочного бюджета `Indexing__MaxEstimatedCostUsd` и продолжает после полуночи по UTC. При исчерпании баланса OpenAI очередь остаётся в `Pending`, а `/stats` показывает причину паузы. После пополнения бот возобновляет обработку при следующей проверке OpenAI. Повторный импорт той же версии пропускает уже известные публикации.

## Остановить или обновить

Для обновления выполни в каталоге установки:

```sh
git pull --ff-only
docker compose -f compose.mvp.yaml up -d --build
```

Обычная команда `docker compose -f compose.mvp.yaml down` сохраняет том PostgreSQL. Опция `--volumes` его удаляет. Сохрани пароль и `.env` при обновлении.
