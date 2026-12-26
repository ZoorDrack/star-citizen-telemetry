-- Control tables are private. The report service gets EXECUTE only.
CREATE TABLE relay.platform_settings (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    registration_mode text NOT NULL DEFAULT 'closed'
        CHECK (registration_mode IN ('closed', 'invite-only', 'public')),
    max_users integer NOT NULL DEFAULT 0 CHECK (max_users >= 0),
    organizations boolean NOT NULL DEFAULT false,
    data_sharing boolean NOT NULL DEFAULT false,
    group_analytics boolean NOT NULL DEFAULT false,
    live_sharing boolean NOT NULL DEFAULT false,
    public_profiles boolean NOT NULL DEFAULT false
);
INSERT INTO relay.platform_settings DEFAULT VALUES;

CREATE TABLE relay.organization (
    org_id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    name text NOT NULL CHECK (length(btrim(name)) BETWEEN 1 AND 100)
);

CREATE TABLE relay.membership (
    org_id uuid NOT NULL REFERENCES relay.organization ON DELETE CASCADE,
    owner_id uuid NOT NULL REFERENCES relay.account ON DELETE CASCADE,
    role text NOT NULL CHECK (role IN ('owner','admin','analyst','member')),
    PRIMARY KEY (org_id, owner_id)
);
CREATE UNIQUE INDEX single_org_owner ON relay.membership (org_id) WHERE role = 'owner';
CREATE INDEX member_orgs ON relay.membership (owner_id, org_id);

CREATE TABLE relay.invitation (
    token_hash bytea PRIMARY KEY CHECK (octet_length(token_hash) = 32),
    org_id uuid NOT NULL REFERENCES relay.organization ON DELETE CASCADE,
    role text NOT NULL DEFAULT 'member' CHECK (role IN ('member','analyst')),
    expires_at timestamptz NOT NULL,
    consumed_at timestamptz,
    revoked_at timestamptz
);

CREATE TABLE relay.team (
    org_id uuid NOT NULL REFERENCES relay.organization ON DELETE CASCADE,
    team_id uuid NOT NULL DEFAULT gen_random_uuid(),
    name text NOT NULL CHECK (length(btrim(name)) BETWEEN 1 AND 100),
    PRIMARY KEY (org_id, team_id)
);

CREATE TABLE relay.team_member (
    org_id uuid NOT NULL,
    team_id uuid NOT NULL,
    owner_id uuid NOT NULL,
    PRIMARY KEY (org_id, team_id, owner_id),
    FOREIGN KEY (org_id, team_id) REFERENCES relay.team ON DELETE CASCADE,
    FOREIGN KEY (org_id, owner_id) REFERENCES relay.membership ON DELETE CASCADE
);

CREATE TABLE relay.operation (
    org_id uuid NOT NULL,
    team_id uuid NOT NULL,
    operation_id uuid NOT NULL DEFAULT gen_random_uuid(),
    starts_at timestamptz NOT NULL,
    ends_at timestamptz NOT NULL CHECK (ends_at > starts_at),
    PRIMARY KEY (org_id, operation_id),
    UNIQUE (org_id, team_id, operation_id),
    FOREIGN KEY (org_id, team_id) REFERENCES relay.team ON DELETE CASCADE
);

-- Consent applies only to the specified category and operation.
CREATE TABLE relay.sharing_permission (
    org_id uuid NOT NULL,
    team_id uuid NOT NULL,
    operation_id uuid NOT NULL,
    owner_id uuid NOT NULL,
    category text NOT NULL CHECK (category IN ('performance','hardware')),
    valid_from timestamptz NOT NULL,
    valid_until timestamptz NOT NULL CHECK (valid_until > valid_from),
    revoked_at timestamptz,
    PRIMARY KEY (org_id, operation_id, owner_id, category),
    FOREIGN KEY (org_id, team_id, operation_id)
        REFERENCES relay.operation (org_id, team_id, operation_id) ON DELETE CASCADE,
    FOREIGN KEY (org_id, team_id, owner_id)
        REFERENCES relay.team_member ON DELETE CASCADE
);

-- No payloads or credentials in audit events.
CREATE TABLE relay.audit_log (
    event_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    occurred_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    actor_id uuid REFERENCES relay.account ON DELETE SET NULL,
    org_id uuid REFERENCES relay.organization ON DELETE SET NULL,
    action text NOT NULL CHECK (action IN ('settings','membership','permission','invitation','operation'))
);

-- The following data is provisioned by the synthetic test fixture only.
-- No reference to game streams, RAW or individual projections.
CREATE TABLE relay.demo_session (
    token_hash bytea PRIMARY KEY CHECK (octet_length(token_hash) = 32),
    owner_id uuid NOT NULL REFERENCES relay.account ON DELETE CASCADE,
    expires_at timestamptz NOT NULL,
    revoked_at timestamptz
);
CREATE TABLE relay.demo_sample (
    org_id uuid NOT NULL,
    team_id uuid NOT NULL,
    operation_id uuid NOT NULL,
    owner_id uuid NOT NULL,
    sampled_at timestamptz NOT NULL,
    fps real NOT NULL CHECK (fps BETWEEN 0 AND 10000),
    PRIMARY KEY (org_id, operation_id, owner_id, sampled_at),
    FOREIGN KEY (org_id, team_id, operation_id)
        REFERENCES relay.operation (org_id, team_id, operation_id) ON DELETE CASCADE,
    FOREIGN KEY (org_id, team_id, owner_id)
        REFERENCES relay.team_member ON DELETE CASCADE
);

-- All three levels are evaluated in a single snapshot. No rows = deny.
CREATE FUNCTION relay.demo_report(session_hash bytea, requested_org uuid, requested_op uuid)
RETURNS TABLE (participants integer, samples integer, average_fps double precision)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
    SELECT count(DISTINCT s.owner_id)::integer, count(*)::integer, avg(s.fps)
    FROM relay.platform_settings AS p
    JOIN relay.operation AS op ON op.org_id = requested_org AND op.operation_id = requested_op
    JOIN relay.demo_session AS viewer ON viewer.token_hash = session_hash
    JOIN relay.membership AS m ON m.org_id = op.org_id AND m.owner_id = viewer.owner_id
    JOIN relay.team_member AS tm ON tm.org_id = op.org_id AND tm.team_id = op.team_id
        AND tm.owner_id = viewer.owner_id
    JOIN relay.demo_sample AS s ON s.org_id = op.org_id AND s.operation_id = op.operation_id
    JOIN relay.sharing_permission AS g ON g.org_id = s.org_id AND g.operation_id = s.operation_id
        AND g.owner_id = s.owner_id AND g.category = 'performance'
    WHERE p.organizations AND p.data_sharing AND p.group_analytics
      AND m.role IN ('owner','admin','analyst')
      AND viewer.revoked_at IS NULL AND viewer.expires_at > statement_timestamp()
      AND g.revoked_at IS NULL AND g.valid_from <= statement_timestamp()
      AND g.valid_until > statement_timestamp()
      AND s.sampled_at >= op.starts_at AND s.sampled_at < op.ends_at
    HAVING count(DISTINCT s.owner_id) >= 2
$$;
REVOKE ALL ON FUNCTION relay.demo_report(bytea, uuid, uuid) FROM PUBLIC;
