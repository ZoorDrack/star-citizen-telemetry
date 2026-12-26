-- An immutable RAW stream can have several derived generations. Only one is visible.
ALTER TABLE relay.performance RENAME COLUMN decoder_version TO generation;
ALTER TABLE relay.performance
  ADD COLUMN game_state integer,
  ADD COLUMN session_no bigint,
  ADD COLUMN gpu_ms real;

ALTER TABLE relay.stream
  ADD COLUMN generation integer NOT NULL DEFAULT 1 CHECK (generation > 0),
  ADD COLUMN decoder_version integer NOT NULL DEFAULT 1,
  ADD COLUMN rebuild_state text NOT NULL DEFAULT 'idle'
    CHECK (rebuild_state IN ('idle','queued','running','done','failed')),
  ADD COLUMN rebuild_position bigint NOT NULL DEFAULT 0,
  ADD COLUMN rebuild_version integer,
  ADD COLUMN rebuilt_at timestamptz;

CREATE TABLE relay.game_session (
  owner_id uuid NOT NULL,
  device_id uuid NOT NULL,
  stream_id uuid NOT NULL,
  generation integer NOT NULL,
  session_no bigint NOT NULL,
  started_at timestamptz NOT NULL,
  last_at timestamptz NOT NULL,
  played_ms bigint NOT NULL CHECK (played_ms >= 0),
  previous_ms bigint,
  last_sequence numeric(20,0) NOT NULL,
  end_reason text CHECK (end_reason IN ('menu','restart','final')),
  PRIMARY KEY (owner_id,device_id,stream_id,generation,session_no),
  FOREIGN KEY (owner_id,device_id,stream_id) REFERENCES relay.stream ON DELETE CASCADE
);
CREATE INDEX session_history ON relay.game_session (owner_id,started_at DESC,stream_id,session_no);
ALTER TABLE relay.game_session ENABLE ROW LEVEL SECURITY;
ALTER TABLE relay.game_session FORCE ROW LEVEL SECURITY;
CREATE POLICY own_sessions ON relay.game_session
  USING (owner_id = nullif(current_setting('relay.owner_id', true), '')::uuid)
  WITH CHECK (owner_id = nullif(current_setting('relay.owner_id', true), '')::uuid);

-- Like projection_job, this queue exposes only work identifiers to the worker.
CREATE TABLE relay.rebuild_queue (
  owner_id uuid NOT NULL,
  device_id uuid NOT NULL,
  stream_id uuid NOT NULL,
  queued_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  PRIMARY KEY (owner_id,device_id,stream_id),
  FOREIGN KEY (owner_id,device_id,stream_id) REFERENCES relay.stream ON DELETE CASCADE
);
CREATE INDEX rebuild_order ON relay.rebuild_queue (queued_at);
