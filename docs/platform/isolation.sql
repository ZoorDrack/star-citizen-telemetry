-- psql, fresh scratch database only. All changes roll back.
\set ON_ERROR_STOP on
BEGIN;
\ir schema.sql
CREATE ROLE relay_fixture NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA relay TO relay_fixture;
GRANT SELECT, INSERT ON relay.account, relay.device, relay.stream, relay.batch, relay.performance TO relay_fixture;
SET LOCAL ROLE relay_fixture;
SET LOCAL search_path = relay, pg_catalog;

DO $$
DECLARE
    a uuid := gen_random_uuid();
    b uuid := gen_random_uuid();
    device uuid := gen_random_uuid();
    other_device uuid := gen_random_uuid();
    stream_key uuid := gen_random_uuid();
    who uuid;
BEGIN
    FOREACH who IN ARRAY ARRAY[a,b]
    LOOP
        PERFORM set_config('relay.owner_id', who::text, true);
        INSERT INTO account VALUES (who, who::text);
        INSERT INTO device VALUES (who, device, sha256(uuid_send(who)));
        INSERT INTO stream (owner_id, device_id, stream_id, schema_sha256, desktop_version)
            VALUES (who, device, stream_key, sha256('fixture'), 'fixture');
        -- Opaque bytes for SQL tests only. The API handles wire validation.
        INSERT INTO batch (owner_id, device_id, stream_id, batch_no, body, sample_count, final_batch)
            VALUES (who, device, stream_key, 0, uuid_send(who), 1, true);
        INSERT INTO performance (owner_id, device_id, stream_id, batch_no,
                                 sample_index, decoder_version, captured_at, frame_sequence)
            VALUES (who, device, stream_key, 0, 0, 1, now(), 18446744073709551615);
        IF (SELECT count(*) FROM batch) <> 1 OR (SELECT count(*) FROM performance) <> 1
            OR (SELECT body_sha256 FROM batch) <> sha256(uuid_send(who)) THEN
            RAISE EXCEPTION 'unexpected visibility or digest';
        END IF;
    END LOOP;
    INSERT INTO device VALUES (b, other_device, sha256('another device'));
    PERFORM set_config('relay.owner_id', a::text, true);
    BEGIN
        INSERT INTO batch (owner_id, device_id, stream_id, batch_no, body, sample_count, final_batch)
            VALUES (b, device, stream_key, 1, 'x', 1, true);
        RAISE EXCEPTION 'cross-owner write succeeded';
    EXCEPTION WHEN insufficient_privilege THEN NULL;
    END;
    BEGIN
        INSERT INTO stream (owner_id, device_id, stream_id, schema_sha256, desktop_version)
            VALUES (a, other_device, stream_key, sha256('fixture'), 'fixture');
        RAISE EXCEPTION 'cross-owner reference succeeded';
    EXCEPTION WHEN foreign_key_violation THEN NULL;
    END;
    BEGIN
        INSERT INTO batch (owner_id, device_id, stream_id, batch_no, body, sample_count, final_batch)
            VALUES (a, device, stream_key, 0, 'x', 1, true);
        RAISE EXCEPTION 'duplicate key accepted';
    EXCEPTION WHEN unique_violation THEN NULL;
    END;
    PERFORM set_config('relay.owner_id', '', true);
    IF EXISTS (SELECT FROM batch) OR EXISTS (SELECT FROM performance) THEN
        RAISE EXCEPTION 'rows visible without owner';
    END IF;
END $$;
ROLLBACK;
