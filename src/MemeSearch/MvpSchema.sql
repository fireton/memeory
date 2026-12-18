CREATE EXTENSION IF NOT EXISTS vector;
CREATE SCHEMA IF NOT EXISTS memeory;
CREATE TABLE IF NOT EXISTS memeory.index_jobs (
    chat_id bigint NOT NULL,
    message_id integer NOT NULL,
    scope text NOT NULL CHECK (scope IN ('main','buffer')),
    source text NOT NULL CHECK (source IN ('export','telegram')),
    locator text NOT NULL,
    fingerprint text NOT NULL,
    pipeline text NOT NULL,
    caption text NOT NULL,
    origin text,
    published_at timestamptz,
    status text NOT NULL DEFAULT 'Pending' CHECK (status IN ('Pending','Processing','Indexed','Failed','Removed')),
    revision bigint NOT NULL DEFAULT 1,
    attempts integer NOT NULL DEFAULT 0,
    next_attempt timestamptz NOT NULL DEFAULT now(),
    lease_until timestamptz,
    lease_id uuid,
    last_error text,
    PRIMARY KEY (chat_id,message_id)
);
CREATE TABLE IF NOT EXISTS memeory.memes (
    chat_id bigint NOT NULL,
    message_id integer NOT NULL,
    analysis jsonb NOT NULL,
    vision_model text NOT NULL,
    embedding_model text NOT NULL,
    prompt_version text NOT NULL,
    visible text NOT NULL,
    keywords text NOT NULL,
    caption text NOT NULL,
    embedding vector(1536) NOT NULL,
    indexed_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (chat_id,message_id),
    FOREIGN KEY (chat_id,message_id) REFERENCES memeory.index_jobs(chat_id,message_id)
);
ALTER TABLE memeory.index_jobs ADD COLUMN IF NOT EXISTS album_file_id text;
CREATE TABLE IF NOT EXISTS memeory.telegram_state (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    next_offset bigint NOT NULL
);
CREATE TABLE IF NOT EXISTS memeory.user_settings (
    user_id bigint PRIMARY KEY,
    scope text NOT NULL CHECK (scope IN ('main','buffer','all'))
);
CREATE TABLE IF NOT EXISTS memeory.api_usage (
    day date PRIMARY KEY,
    input_tokens bigint NOT NULL,
    output_tokens bigint NOT NULL,
    estimated_usd numeric NOT NULL
);
CREATE TABLE IF NOT EXISTS memeory.delivered_results (
    owner_id bigint NOT NULL,
    returned_id integer NOT NULL,
    chat_id bigint NOT NULL,
    message_id integer NOT NULL,
    album_id integer,
    album_position integer,
    PRIMARY KEY (owner_id, returned_id),
    UNIQUE (owner_id, album_id, album_position)
);
