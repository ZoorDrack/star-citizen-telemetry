create table "auth_user" ("id" uuid default pg_catalog.gen_random_uuid() not null primary key, "name" text not null, "email" text not null unique, "emailVerified" boolean not null, "image" text, "createdAt" timestamptz default CURRENT_TIMESTAMP not null, "updatedAt" timestamptz default CURRENT_TIMESTAMP not null);

create table "auth_session" ("id" uuid default pg_catalog.gen_random_uuid() not null primary key, "expiresAt" timestamptz not null, "token" text not null unique, "createdAt" timestamptz default CURRENT_TIMESTAMP not null, "updatedAt" timestamptz not null, "ipAddress" text, "userAgent" text, "userId" uuid not null references "auth_user" ("id") on delete cascade);

create table "auth_account" ("id" uuid default pg_catalog.gen_random_uuid() not null primary key, "accountId" text not null, "providerId" text not null, "userId" uuid not null references "auth_user" ("id") on delete cascade, "accessToken" text, "refreshToken" text, "idToken" text, "accessTokenExpiresAt" timestamptz, "refreshTokenExpiresAt" timestamptz, "scope" text, "password" text, "createdAt" timestamptz default CURRENT_TIMESTAMP not null, "updatedAt" timestamptz not null);

create table "auth_verification" ("id" uuid default pg_catalog.gen_random_uuid() not null primary key, "identifier" text not null, "value" text not null, "expiresAt" timestamptz not null, "createdAt" timestamptz default CURRENT_TIMESTAMP not null, "updatedAt" timestamptz default CURRENT_TIMESTAMP not null);

create index "auth_session_userId_idx" on "auth_session" ("userId");

create index "auth_account_userId_idx" on "auth_account" ("userId");

create index "auth_verification_identifier_idx" on "auth_verification" ("identifier");

-- Relay uses the Better Auth UUID as its RLS owner_id.
ALTER TABLE relay.account ADD COLUMN platform_role text NOT NULL DEFAULT 'user'
    CHECK (platform_role IN ('user','admin'));
CREATE TABLE relay.installation (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    admin_id uuid NOT NULL REFERENCES relay.account(owner_id),
    FOREIGN KEY (admin_id) REFERENCES auth_user(id),
    created_at timestamptz NOT NULL DEFAULT now()
);

ALTER TABLE relay.device
    ADD COLUMN name text NOT NULL DEFAULT 'Relay Desktop' CHECK (length(btrim(name)) BETWEEN 1 AND 64),
    ADD COLUMN created_at timestamptz NOT NULL DEFAULT now(),
    ADD COLUMN paired_at timestamptz,
    ADD COLUMN pair_until timestamptz;

CREATE TABLE relay.pairing (
    pairing_id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    code_hash bytea NOT NULL UNIQUE CHECK (octet_length(code_hash) = 32),
    poll_hash bytea NOT NULL UNIQUE CHECK (octet_length(poll_hash) = 32),
    name text NOT NULL CHECK (length(btrim(name)) BETWEEN 1 AND 64),
    expires_at timestamptz NOT NULL DEFAULT now() + interval '5 minutes',
    owner_id uuid,
    device_id uuid,
    FOREIGN KEY (owner_id, device_id) REFERENCES relay.device MATCH FULL ON DELETE CASCADE
);
CREATE INDEX pairing_expiry ON relay.pairing (expires_at);

-- Only an exact device credential can select this row outside a browser session.
CREATE POLICY verify_device ON relay.device FOR SELECT
    USING (token_hash = decode(nullif(current_setting('relay.device_hash', true), ''), 'hex')
           AND paired_at IS NOT NULL AND revoked_at IS NULL);
