-- Immutable batch bytes stay in relay.batch. Everything below is derived or operational.
ALTER TABLE relay.account ADD COLUMN raw_bytes bigint NOT NULL DEFAULT 0 CHECK (raw_bytes >= 0);
ALTER TABLE relay.device ADD COLUMN simulator boolean NOT NULL DEFAULT false;
CREATE UNIQUE INDEX one_simulator ON relay.device(owner_id) WHERE simulator;

ALTER TABLE relay.stream
  ADD COLUMN ref uuid NOT NULL DEFAULT gen_random_uuid() UNIQUE,
  ADD COLUMN started_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  ADD COLUMN received_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  ADD COLUMN raw_bytes bigint NOT NULL DEFAULT 0,
  ADD COLUMN samples bigint NOT NULL DEFAULT 0,
  ADD COLUMN projected bigint NOT NULL DEFAULT 0,
  ADD COLUMN errors bigint NOT NULL DEFAULT 0;
CREATE INDEX recent_streams ON relay.stream (owner_id, received_at DESC);

ALTER TABLE relay.performance
  ADD COLUMN frame_ms real,
  ADD COLUMN ping_ms real,
  ADD COLUMN loss_percent real,
  ADD COLUMN cpu_percent real,
  ADD COLUMN gpu_percent real,
  ADD COLUMN cpu_celsius real,
  ADD COLUMN gpu_celsius real,
  ADD COLUMN gap_until timestamptz;
CREATE INDEX series_window ON relay.performance
  (owner_id, device_id, stream_id, decoder_version, captured_at DESC);

-- The worker can discover jobs across owners. No credentials, payload or metric in this table.
CREATE TABLE relay.projection_job (
  job_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  owner_id uuid NOT NULL,
  device_id uuid NOT NULL,
  stream_id uuid NOT NULL,
  batch_no bigint NOT NULL,
  UNIQUE(owner_id, device_id, stream_id, batch_no),
  FOREIGN KEY (owner_id, device_id, stream_id, batch_no) REFERENCES relay.batch ON DELETE CASCADE
);
