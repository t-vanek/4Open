-- P3 isolated store. Run once as the migration role in an empty database.
-- A conflicting schema is an error. The application role receives no DDL rights.
BEGIN;
CREATE SCHEMA identity;
CREATE SCHEMA game;
CREATE SCHEMA economy;
CREATE SCHEMA runtime;
CREATE SCHEMA operations;

CREATE TABLE operations.schema_versions (
    version integer PRIMARY KEY,
    applied_at timestamptz NOT NULL DEFAULT clock_timestamp()
);

CREATE TABLE identity.worlds (
    world_id uuid PRIMARY KEY
);

CREATE TABLE runtime.authority (
    world_id uuid NOT NULL REFERENCES identity.worlds,
    region text NOT NULL CHECK (region <> ''),
    owner_id text NOT NULL CHECK (owner_id <> ''),
    generation bigint NOT NULL CHECK (generation > 0),
    active boolean NOT NULL,
    valid_until timestamptz NOT NULL,
    PRIMARY KEY (world_id, region)
);

-- Character ids in this local profile are world-wide keys. Legacy group-local ids
-- first enter the separate staging mapping, never a direct insert here.
CREATE TABLE game.players (
    world_id uuid NOT NULL,
    character_id bigint NOT NULL CHECK (character_id > 0),
    region text NOT NULL,
    coins bigint NOT NULL CHECK (coins >= 0),
    inventory_version bigint NOT NULL CHECK (inventory_version > 0),
    capacity integer NOT NULL CHECK (capacity > 0),
    PRIMARY KEY (world_id, character_id),
    FOREIGN KEY (world_id, region) REFERENCES runtime.authority
);

CREATE TABLE economy.items (
    world_id uuid NOT NULL,
    item_id bigint NOT NULL CHECK (item_id > 0),
    owner_id bigint NOT NULL,
    slot integer NOT NULL CHECK (slot >= 0),
    quantity integer NOT NULL DEFAULT 1 CHECK (quantity > 0),
    version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
    PRIMARY KEY (world_id, item_id),
    UNIQUE (world_id, owner_id, slot),
    FOREIGN KEY (world_id, owner_id) REFERENCES game.players
);

CREATE TABLE economy.trade_agreements (
    world_id uuid NOT NULL,
    agreement_id uuid NOT NULL,
    seller_id bigint NOT NULL,
    buyer_id bigint NOT NULL CHECK (seller_id <> buyer_id),
    seller_approved boolean NOT NULL,
    buyer_approved boolean NOT NULL,
    seller_version bigint NOT NULL CHECK (seller_version > 0),
    buyer_version bigint NOT NULL CHECK (buyer_version > 0),
    item_id bigint NOT NULL,
    item_version bigint NOT NULL CHECK (item_version > 0),
    target_slot integer NOT NULL CHECK (target_slot >= 0),
    price bigint NOT NULL CHECK (price > 0),
    consumed boolean NOT NULL DEFAULT false,
    PRIMARY KEY (world_id, agreement_id),
    FOREIGN KEY (world_id, seller_id) REFERENCES game.players,
    FOREIGN KEY (world_id, buyer_id) REFERENCES game.players,
    FOREIGN KEY (world_id, item_id) REFERENCES economy.items
);

CREATE TABLE game.quest_runs (
    world_id uuid NOT NULL,
    run_id uuid NOT NULL,
    character_id bigint NOT NULL,
    quest_id bigint NOT NULL,
    version bigint NOT NULL CHECK (version > 0),
    eligible boolean NOT NULL,
    completed boolean NOT NULL DEFAULT false,
    reward_index integer NOT NULL CHECK (reward_index >= 0),
    reward_id bigint NOT NULL CHECK (reward_id > 0),
    quantity integer NOT NULL CHECK (quantity > 0),
    PRIMARY KEY (world_id, run_id),
    UNIQUE (world_id, run_id, character_id),
    FOREIGN KEY (world_id, character_id) REFERENCES game.players
);

CREATE TABLE operations.receipts (
    world_id uuid NOT NULL REFERENCES identity.worlds,
    operation_id uuid NOT NULL,
    actor_id bigint NOT NULL,
    kind text NOT NULL CHECK (kind IN ('trade', 'quest', 'move')),
    fingerprint bytea NOT NULL CHECK (octet_length(fingerprint) = 32),
    message_id uuid,
    mail_id uuid,
    seller_coins bigint,
    buyer_coins bigint,
    stream_version bigint,
    committed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (world_id, operation_id),
    UNIQUE (world_id, operation_id, message_id),
    FOREIGN KEY (world_id, actor_id) REFERENCES game.players,
    CHECK ((kind = 'move') = (stream_version IS NOT NULL)),
    CHECK ((kind <> 'move') = (message_id IS NOT NULL)),
    CHECK ((kind = 'quest') = (mail_id IS NOT NULL)),
    CHECK ((kind = 'trade') = (seller_coins IS NOT NULL AND buyer_coins IS NOT NULL))
);

CREATE TABLE economy.reward_claims (
    world_id uuid NOT NULL,
    run_id uuid NOT NULL,
    reward_index integer NOT NULL,
    operation_id uuid NOT NULL,
    mail_id uuid NOT NULL,
    PRIMARY KEY (world_id, run_id, reward_index),
    UNIQUE (world_id, run_id, reward_index, mail_id),
    UNIQUE (world_id, mail_id),
    UNIQUE (world_id, operation_id),
    FOREIGN KEY (world_id, run_id) REFERENCES game.quest_runs,
    FOREIGN KEY (world_id, operation_id) REFERENCES operations.receipts DEFERRABLE INITIALLY DEFERRED
);

-- A claim remains valid when mail is picked up or later removed.
CREATE TABLE game.mail (
    world_id uuid NOT NULL,
    mail_id uuid NOT NULL,
    receiver_id bigint NOT NULL,
    run_id uuid NOT NULL,
    reward_index integer NOT NULL,
    reward_id bigint NOT NULL CHECK (reward_id > 0),
    quantity integer NOT NULL CHECK (quantity > 0),
    claimed boolean NOT NULL DEFAULT false,
    PRIMARY KEY (world_id, mail_id),
    FOREIGN KEY (world_id, run_id, reward_index, mail_id)
        REFERENCES economy.reward_claims (world_id, run_id, reward_index, mail_id),
    FOREIGN KEY (world_id, run_id, receiver_id) REFERENCES game.quest_runs (world_id, run_id, character_id)
);

CREATE TABLE operations.outbox (
    world_id uuid NOT NULL,
    message_id uuid NOT NULL,
    operation_id uuid NOT NULL,
    recipient_id bigint NOT NULL,
    delivered boolean NOT NULL DEFAULT false,
    queued_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (world_id, message_id),
    UNIQUE (world_id, operation_id),
    UNIQUE (world_id, message_id, recipient_id),
    FOREIGN KEY (world_id, operation_id, message_id)
        REFERENCES operations.receipts (world_id, operation_id, message_id) DEFERRABLE INITIALLY DEFERRED,
    FOREIGN KEY (world_id, recipient_id) REFERENCES game.players
);

CREATE INDEX pending_messages ON operations.outbox (world_id, queued_at, message_id) WHERE NOT delivered;

CREATE TABLE operations.inbox (
    world_id uuid NOT NULL,
    recipient_id bigint NOT NULL,
    message_id uuid NOT NULL,
    PRIMARY KEY (world_id, recipient_id, message_id),
    FOREIGN KEY (world_id, message_id, recipient_id)
        REFERENCES operations.outbox (world_id, message_id, recipient_id)
);

CREATE TABLE game.notifications (
    world_id uuid NOT NULL,
    character_id bigint NOT NULL,
    message_id uuid NOT NULL,
    PRIMARY KEY (world_id, character_id, message_id),
    FOREIGN KEY (world_id, character_id, message_id) REFERENCES operations.inbox
);

CREATE TABLE runtime.streams (
    world_id uuid NOT NULL REFERENCES identity.worlds,
    stream_id text NOT NULL,
    version bigint NOT NULL CHECK (version >= 0),
    authority_region text,
    layout_digest bytea CHECK (layout_digest IS NULL OR octet_length(layout_digest) = 32),
    CHECK ((authority_region IS NULL) = (layout_digest IS NULL)),
    FOREIGN KEY (world_id, authority_region) REFERENCES runtime.authority,
    PRIMARY KEY (world_id, stream_id)
);

CREATE TABLE runtime.events (
    world_id uuid NOT NULL,
    stream_id text NOT NULL,
    version bigint NOT NULL CHECK (version > 0),
    operation_id uuid NOT NULL,
    event_index integer NOT NULL CHECK (event_index >= 0),
    schema_version integer NOT NULL CHECK (schema_version > 0),
    generation bigint NOT NULL CHECK (generation > 0),
    step bigint NOT NULL CHECK (step >= 0),
    occurred_at timestamptz NOT NULL,
    payload bytea NOT NULL,
    digest bytea NOT NULL CHECK (octet_length(digest) = 32),
    PRIMARY KEY (world_id, stream_id, version),
    UNIQUE (world_id, operation_id, event_index),
    FOREIGN KEY (world_id, stream_id) REFERENCES runtime.streams,
    FOREIGN KEY (world_id, operation_id) REFERENCES operations.receipts DEFERRABLE INITIALLY DEFERRED
);

CREATE TABLE runtime.snapshots (
    world_id uuid NOT NULL,
    stream_id text NOT NULL,
    version bigint NOT NULL CHECK (version > 0),
    generation bigint NOT NULL CHECK (generation > 0),
    layout bigint NOT NULL CHECK (layout > 0),
    payload bytea NOT NULL,
    digest bytea NOT NULL CHECK (octet_length(digest) = 32),
    PRIMARY KEY (world_id, stream_id, version),
    FOREIGN KEY (world_id, stream_id) REFERENCES runtime.streams
);

INSERT INTO operations.schema_versions VALUES (1);
COMMIT;
