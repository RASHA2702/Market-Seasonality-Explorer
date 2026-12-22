-- Merchants' own sign-in (milestone M6): the links staff make to set one up, what each merchant signs in with, and its sessions and
-- log, kept like the reviewers' (010). One transaction; records itself in ops.schema_migration.
--
-- Nothing here is any use to someone who only reads the database: a link and a session token are kept as SHA-256, a password as its
-- hash, and an authenticator key is encrypted under a key that is in the gateway's settings and never in the database.

BEGIN;

ALTER TABLE gateway.merchant_action
    DROP CONSTRAINT merchant_action_action_check,
    DROP CONSTRAINT ck_merchant_action_reason,
    ADD CONSTRAINT merchant_action_action_check CHECK (action IN (
        'OPENED', 'ACTIVATED', 'SUSPENDED', 'RESUMED', 'RENAMED', 'TIER_CHANGED', 'TERMS_CHANGED', 'KEY_CREATED', 'KEY_REVOKED',
        'INVITED', 'SIGN_IN_SET', 'SIGN_IN_REMOVED')),
    -- Only what a merchant does itself can go without a reason.
    ADD CONSTRAINT ck_merchant_action_reason CHECK (
        action IN ('KEY_CREATED', 'KEY_REVOKED', 'SIGN_IN_SET') OR btrim(coalesce(reason, '')) <> '');

-- The links staff make so that a merchant can set up its sign-in. A merchant has one that is open at most: it is closed when it is
-- used, replaced or taken back, and works no longer than expires_at.
CREATE TABLE gateway.merchant_invitation (
    invitation_id UUID PRIMARY KEY,
    client_id TEXT NOT NULL REFERENCES gateway.merchant (client_id),
    token_sha256 CHAR(64) NOT NULL UNIQUE CHECK (token_sha256 ~ '^[0-9a-f]{64}$'),
    created_at TIMESTAMPTZ NOT NULL,
    created_by TEXT NOT NULL CHECK (btrim(created_by) <> ''),
    expires_at TIMESTAMPTZ NOT NULL,
    closed_at TIMESTAMPTZ,
    CONSTRAINT ck_merchant_invitation_times CHECK (expires_at > created_at)
);
CREATE UNIQUE INDEX uq_merchant_invitation_open ON gateway.merchant_invitation (client_id) WHERE closed_at IS NULL;

CREATE FUNCTION gateway.guard_merchant_invitation() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF OLD.closed_at IS NOT NULL
       OR NEW.closed_at IS NULL
       OR (NEW.invitation_id, NEW.client_id, NEW.token_sha256, NEW.created_at, NEW.created_by, NEW.expires_at)
          IS DISTINCT FROM (OLD.invitation_id, OLD.client_id, OLD.token_sha256, OLD.created_at, OLD.created_by, OLD.expires_at) THEN
        RAISE EXCEPTION 'invitation %: it can only be closed, once', OLD.invitation_id USING ERRCODE = 'LG004';
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER merchant_invitation_guard BEFORE UPDATE ON gateway.merchant_invitation
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_merchant_invitation();
CREATE TRIGGER merchant_invitation_no_delete BEFORE DELETE ON gateway.merchant_invitation
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER merchant_invitation_no_truncate BEFORE TRUNCATE ON gateway.merchant_invitation
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();

-- What each merchant signs in with. It has one at most. When that ends (another is set, or staff remove it) the row stays, so that it is
-- known when the merchant had which, and both secrets are wiped.
CREATE TABLE gateway.merchant_sign_in (
    sign_in_id UUID PRIMARY KEY,
    client_id TEXT NOT NULL REFERENCES gateway.merchant (client_id),
    -- Neither can be stored as it is: a hash and an encrypted text each have a form of their own.
    password_hash TEXT CHECK (password_hash ~ '^pbkdf2-sha256:[1-9][0-9]*:[A-Za-z0-9_-]{22}:[A-Za-z0-9_-]{43}$'),
    authenticator_key TEXT CHECK (authenticator_key ~ '^v1\.[0-9a-f]{8}\.[A-Za-z0-9_-]{38,}$'),
    set_at TIMESTAMPTZ NOT NULL,
    ended_at TIMESTAMPTZ,
    CONSTRAINT ck_merchant_sign_in_secrets CHECK (
        (password_hash IS NULL) = (ended_at IS NOT NULL) AND (authenticator_key IS NULL) = (ended_at IS NOT NULL))
);
CREATE UNIQUE INDEX uq_merchant_sign_in_active ON gateway.merchant_sign_in (client_id) WHERE ended_at IS NULL;

CREATE FUNCTION gateway.guard_merchant_sign_in() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF OLD.ended_at IS NOT NULL THEN
        RAISE EXCEPTION 'merchant sign-in % has ended, so it cannot change', OLD.sign_in_id USING ERRCODE = 'LG004';
    END IF;
    IF (NEW.sign_in_id, NEW.client_id, NEW.set_at) IS DISTINCT FROM (OLD.sign_in_id, OLD.client_id, OLD.set_at)
       OR (NEW.ended_at IS NULL AND NEW.password_hash IS DISTINCT FROM OLD.password_hash) THEN
        RAISE EXCEPTION 'merchant sign-in %: it can only end, or have its authenticator key encrypted again', OLD.sign_in_id
            USING ERRCODE = 'LG004';
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER merchant_sign_in_guard BEFORE UPDATE ON gateway.merchant_sign_in
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_merchant_sign_in();
CREATE TRIGGER merchant_sign_in_no_delete BEFORE DELETE ON gateway.merchant_sign_in
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER merchant_sign_in_no_truncate BEFORE TRUNCATE ON gateway.merchant_sign_in
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();

-- Sign-in state, one row per merchant that someone tried to sign in as. wrong_passwords are the ones since its last sign-in: they lead
-- to no pause, and are only counted, because anyone on the internet can try them. A reviewer's do lead to a pause, so there it stays 0.
ALTER TABLE ops.reviewer_guard ADD COLUMN wrong_passwords INTEGER NOT NULL DEFAULT 0 CHECK (wrong_passwords >= 0);
CREATE TABLE ops.merchant_guard (
    client_id TEXT PRIMARY KEY REFERENCES gateway.merchant (client_id),
    failed_attempts INTEGER NOT NULL DEFAULT 0 CHECK (failed_attempts >= 0),
    locked_until TIMESTAMPTZ,
    last_totp_step BIGINT NOT NULL DEFAULT 0 CHECK (last_totp_step >= 0),
    wrong_passwords INTEGER NOT NULL DEFAULT 0 CHECK (wrong_passwords >= 0)
);

-- A session is found by the SHA-256 of its token; the token itself is never stored.
CREATE TABLE ops.merchant_session (
    session_id UUID PRIMARY KEY,
    token_sha256 BYTEA NOT NULL UNIQUE CHECK (octet_length(token_sha256) = 32),
    client_id TEXT NOT NULL REFERENCES gateway.merchant (client_id),
    credential_fingerprint BYTEA NOT NULL CHECK (octet_length(credential_fingerprint) = 32),
    created_at TIMESTAMPTZ NOT NULL,
    last_seen_at TIMESTAMPTZ NOT NULL,
    expires_at TIMESTAMPTZ NOT NULL,
    ended_at TIMESTAMPTZ,
    CONSTRAINT ck_merchant_session_times CHECK (
        last_seen_at >= created_at AND expires_at > created_at AND (ended_at IS NULL OR ended_at >= created_at))
);
CREATE INDEX ix_merchant_session_client ON ops.merchant_session (client_id, created_at DESC);

CREATE FUNCTION ops.guard_merchant_session() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF OLD.ended_at IS NOT NULL
       OR (NEW.session_id, NEW.token_sha256, NEW.client_id, NEW.credential_fingerprint, NEW.created_at, NEW.expires_at)
          IS DISTINCT FROM (OLD.session_id, OLD.token_sha256, OLD.client_id, OLD.credential_fingerprint, OLD.created_at, OLD.expires_at)
       OR NEW.last_seen_at < OLD.last_seen_at THEN
        RAISE EXCEPTION 'a merchant session can only be used, then ended once' USING ERRCODE = 'LG005';
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER merchant_session_guard BEFORE UPDATE ON ops.merchant_session
    FOR EACH ROW EXECUTE FUNCTION ops.guard_merchant_session();
CREATE TRIGGER merchant_session_no_delete BEFORE DELETE ON ops.merchant_session
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER merchant_session_no_truncate BEFORE TRUNCATE ON ops.merchant_session
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();

-- Every sign-in, sign-out and pause, and every failure with the right password. Append-only.
CREATE TABLE ops.merchant_access_event (
    event_id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    client_id TEXT NOT NULL REFERENCES gateway.merchant (client_id),
    kind TEXT NOT NULL CHECK (kind IN ('SIGNED_IN', 'SIGN_IN_FAILED', 'LOCKED_OUT', 'SIGN_IN_BLOCKED', 'SIGNED_OUT')),
    occurred_at TIMESTAMPTZ NOT NULL,
    session_id UUID REFERENCES ops.merchant_session (session_id),
    CONSTRAINT ck_merchant_access_event_session CHECK ((kind IN ('SIGNED_IN', 'SIGNED_OUT')) = (session_id IS NOT NULL))
);
CREATE INDEX ix_merchant_access_event_client ON ops.merchant_access_event (client_id, event_id DESC);
CREATE TRIGGER merchant_access_event_append_only BEFORE UPDATE OR DELETE ON ops.merchant_access_event
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER merchant_access_event_no_truncate BEFORE TRUNCATE ON ops.merchant_access_event
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();

INSERT INTO ops.schema_migration (version) VALUES ('035_merchant_sign_in');

COMMIT;
