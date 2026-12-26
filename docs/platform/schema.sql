-- Design fixture for an EMPTY PostgreSQL 16+ database. See database.md.
-- Apply as migration owner. Never use that role for HTTP requests.
CREATE SCHEMA relay;

CREATE TABLE relay.account (
    owner_id uuid PRIMARY KEY,
    auth_subject text NOT NULL UNIQUE
);

CREATE TABLE relay.device (
    owner_id uuid NOT NULL REFERENCES relay.account ON DELETE CASCADE,
    device_id uuid NOT NULL,
    token_hash bytea NOT NULL UNIQUE CHECK (octet_length(token_hash) = 32),
    revoked_at timestamptz,
    PRIMARY KEY (owner_id, device_id)
);

CREATE TABLE relay.stream (
    owner_id uuid NOT NULL,
    device_id uuid NOT NULL,
    stream_id uuid NOT NULL,
    schema_sha256 bytea NOT NULL CHECK (octet_length(schema_sha256) = 32),
    desktop_version text NOT NULL CHECK (octet_length(desktop_version) BETWEEN 1 AND 128),
    game_build text CHECK (octet_length(game_build) BETWEEN 1 AND 128),
    next_no bigint NOT NULL DEFAULT 0 CHECK (next_no >= 0),
    closed boolean NOT NULL DEFAULT false,
    PRIMARY KEY (owner_id, device_id, stream_id),
    FOREIGN KEY (owner_id, device_id) REFERENCES relay.device ON DELETE CASCADE
);

CREATE TABLE relay.batch (
    owner_id uuid NOT NULL,
    device_id uuid NOT NULL,
    stream_id uuid NOT NULL,
    batch_no bigint NOT NULL CHECK (batch_no BETWEEN 0 AND 9223372036854775806),
    received_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    body bytea NOT NULL CHECK (octet_length(body) BETWEEN 1 AND 4194304),
    body_sha256 bytea GENERATED ALWAYS AS (sha256(body)) STORED,
    sample_count integer NOT NULL CHECK (sample_count BETWEEN 0 AND 512),
    final_batch boolean NOT NULL,
    CHECK (sample_count > 0 OR final_batch),
    status text NOT NULL DEFAULT 'pending' CHECK (status IN ('pending','done','error')),
    PRIMARY KEY (owner_id, device_id, stream_id, batch_no),
    FOREIGN KEY (owner_id, device_id, stream_id) REFERENCES relay.stream ON DELETE CASCADE
);
ALTER TABLE relay.batch ALTER COLUMN body SET STORAGE EXTERNAL;
CREATE INDEX batch_work ON relay.batch (owner_id, received_at) WHERE status = 'pending';

-- Example projection. Other categories can be added without changing RAW.
CREATE TABLE relay.performance (
    owner_id uuid NOT NULL,
    device_id uuid NOT NULL,
    stream_id uuid NOT NULL,
    batch_no bigint NOT NULL,
    sample_index integer NOT NULL CHECK (sample_index BETWEEN 0 AND 511),
    decoder_version integer NOT NULL CHECK (decoder_version > 0),
    captured_at timestamptz NOT NULL,
    game_at timestamptz,
    frame_sequence numeric(20,0) CHECK (frame_sequence BETWEEN 0 AND 18446744073709551615),
    fps real,
    server_fps real,
    PRIMARY KEY (owner_id, device_id, stream_id, batch_no, sample_index, decoder_version),
    FOREIGN KEY (owner_id, device_id, stream_id, batch_no) REFERENCES relay.batch ON DELETE CASCADE
);
CREATE INDEX performance_time ON relay.performance (owner_id, decoder_version, captured_at);

-- Apply the same tenant boundary to parent, RAW and derived rows.
DO $$
DECLARE
    relation_name text;
BEGIN
    FOREACH relation_name IN ARRAY ARRAY['account','device','stream','batch','performance']
    LOOP
        EXECUTE format('ALTER TABLE relay.%I ENABLE ROW LEVEL SECURITY', relation_name);
        EXECUTE format('ALTER TABLE relay.%I FORCE ROW LEVEL SECURITY', relation_name);
        EXECUTE format($policy$
            CREATE POLICY own_rows ON relay.%I
            USING (owner_id = nullif(current_setting('relay.owner_id', true), '')::uuid)
            WITH CHECK (owner_id = nullif(current_setting('relay.owner_id', true), '')::uuid)
        $policy$, relation_name);
    END LOOP;
END $$;
