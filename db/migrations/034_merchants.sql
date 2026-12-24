-- Merchants the gateway keeps itself (milestone M6): how each is set up, its history and its API keys. One transaction; records
-- itself in ops.schema_migration.
--
-- Until now every merchant was written in the gateway's settings, and gateway.api_client held one row for each, refreshed from the
-- settings when the gateway starts. A merchant the gateway keeps has a row there too, because payments, refunds and the books refer
-- to it, but the settings never touch that row: source says who keeps the merchant, and never changes.

BEGIN;

ALTER TABLE gateway.api_client
    ADD COLUMN source TEXT NOT NULL DEFAULT 'SETTINGS' CHECK (source IN ('SETTINGS', 'GATEWAY')),
    ALTER COLUMN key_sha256 DROP NOT NULL,
    -- One in the settings has one key, kept here. One the gateway keeps has its keys in gateway.merchant_api_key.
    ADD CONSTRAINT ck_api_client_key CHECK ((source = 'SETTINGS') = (key_sha256 IS NOT NULL)),
    ADD CONSTRAINT ck_api_client_gateway CHECK (source = 'SETTINGS' OR (role = 'MERCHANT' AND client_id ~ '^[a-z][a-z0-9-]{1,62}[a-z0-9]$')),
    ADD CONSTRAINT uq_api_client_source UNIQUE (client_id, source);

CREATE FUNCTION gateway.guard_api_client_source() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.source <> OLD.source THEN
        RAISE EXCEPTION 'merchant %: who keeps it cannot change', OLD.client_id USING ERRCODE = 'LG004';
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER api_client_source_guard BEFORE UPDATE ON gateway.api_client
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_api_client_source();

CREATE TABLE gateway.merchant (
    client_id TEXT PRIMARY KEY,
    -- Always GATEWAY, and part of the reference below, so an account can never be given to a merchant kept in the settings.
    source TEXT NOT NULL DEFAULT 'GATEWAY' CHECK (source = 'GATEWAY'),
    name TEXT NOT NULL CHECK (btrim(name) <> '' AND length(name) <= 100),
    status TEXT NOT NULL CHECK (status IN ('ONBOARDING', 'ACTIVE', 'SUSPENDED')),
    tier TEXT NOT NULL CHECK (tier IN ('STANDARD', 'VERIFIED')),
    -- The merchant's own commercial terms, in rupees where they are money. What is NULL is the gateway's rule.
    fee_basis_points INTEGER CHECK (fee_basis_points BETWEEN 0 AND 9999),
    fixed_fee NUMERIC CHECK (fixed_fee BETWEEN 0 AND 10000 AND fixed_fee = round(fixed_fee, 2)),
    minimum_fee NUMERIC CHECK (minimum_fee BETWEEN 0 AND 10000 AND minimum_fee = round(minimum_fee, 2)),
    schedule_mode TEXT CHECK (schedule_mode IN ('IMMEDIATE', 'DAILY')),
    schedule_cut_off TIME CHECK (schedule_cut_off < TIME '24:00' AND extract(second FROM schedule_cut_off) = 0),
    schedule_delay_days INTEGER CHECK (schedule_delay_days BETWEEN 0 AND 30),
    opened_at TIMESTAMPTZ NOT NULL,
    row_version INTEGER NOT NULL,
    FOREIGN KEY (client_id, source) REFERENCES gateway.api_client (client_id, source)
);

-- An account starts onboarding, on the standard limits. After that its status moves one step at a time, and its ID and the day it
-- was opened never change. Accounts are never deleted: the books name them.
CREATE FUNCTION gateway.guard_merchant() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'INSERT' THEN
        IF NEW.status <> 'ONBOARDING' OR NEW.tier <> 'STANDARD' OR NEW.row_version <> 1 THEN
            RAISE EXCEPTION 'merchant % must start onboarding, on the standard limits', NEW.client_id USING ERRCODE = 'LG004';
        END IF;
        RETURN NEW;
    END IF;
    IF NEW.client_id <> OLD.client_id OR NEW.opened_at <> OLD.opened_at THEN
        RAISE EXCEPTION 'merchant %: its ID and when it was opened cannot change', OLD.client_id USING ERRCODE = 'LG004';
    END IF;
    IF NEW.status <> OLD.status
       AND (OLD.status, NEW.status) NOT IN (('ONBOARDING', 'ACTIVE'), ('ACTIVE', 'SUSPENDED'), ('SUSPENDED', 'ACTIVE')) THEN
        RAISE EXCEPTION 'merchant % cannot go from % to %', OLD.client_id, OLD.status, NEW.status USING ERRCODE = 'LG004';
    END IF;
    IF NEW.row_version <> OLD.row_version + 1 THEN
        RAISE EXCEPTION 'merchant %: every change moves its version by one', OLD.client_id USING ERRCODE = 'LG004';
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER merchant_guard BEFORE INSERT OR UPDATE ON gateway.merchant
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_merchant();
CREATE TRIGGER merchant_no_delete BEFORE DELETE ON gateway.merchant
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER merchant_no_truncate BEFORE TRUNCATE ON gateway.merchant
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();
CREATE INDEX ix_merchant_opened ON gateway.merchant (opened_at DESC, client_id);

-- Everything done to a merchant: who, what, when and why, and what it was set to. Append-only.
CREATE TABLE gateway.merchant_action (
    client_id TEXT NOT NULL REFERENCES gateway.merchant (client_id),
    sequence INTEGER NOT NULL CHECK (sequence >= 1),
    action TEXT NOT NULL CHECK (action IN (
        'OPENED', 'ACTIVATED', 'SUSPENDED', 'RESUMED', 'RENAMED', 'TIER_CHANGED', 'TERMS_CHANGED', 'KEY_CREATED', 'KEY_REVOKED')),
    actor TEXT NOT NULL CHECK (btrim(actor) <> ''),
    reason TEXT CHECK (length(reason) <= 2000),
    detail TEXT CHECK (length(detail) <= 1000),
    occurred_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (client_id, sequence),
    -- Only a merchant's own changes to its own keys can go without a reason.
    CONSTRAINT ck_merchant_action_reason CHECK (action IN ('KEY_CREATED', 'KEY_REVOKED') OR btrim(coalesce(reason, '')) <> '')
);
CREATE TRIGGER merchant_action_append_only BEFORE UPDATE OR DELETE ON gateway.merchant_action
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER merchant_action_no_truncate BEFORE TRUNCATE ON gateway.merchant_action
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();

-- API keys: the SHA-256 of each, never the key, and its last four characters so that people can tell two apart.
CREATE TABLE gateway.merchant_api_key (
    key_id UUID PRIMARY KEY,
    -- The order they were made in, also between keys made at the same instant.
    key_number BIGINT GENERATED ALWAYS AS IDENTITY UNIQUE,
    client_id TEXT NOT NULL REFERENCES gateway.merchant (client_id),
    key_sha256 CHAR(64) NOT NULL UNIQUE CHECK (key_sha256 ~ '^[0-9a-f]{64}$'),
    hint TEXT NOT NULL CHECK (length(hint) = 4),
    label TEXT CHECK (btrim(label) <> '' AND length(label) <= 100),
    created_at TIMESTAMPTZ NOT NULL,
    created_by TEXT NOT NULL CHECK (btrim(created_by) <> ''),
    last_used_at TIMESTAMPTZ,
    revoked_at TIMESTAMPTZ,
    revoked_by TEXT CHECK (btrim(revoked_by) <> ''),
    CONSTRAINT ck_merchant_api_key_revoked CHECK ((revoked_at IS NULL) = (revoked_by IS NULL))
);
CREATE INDEX ix_merchant_api_key_client ON gateway.merchant_api_key (client_id, key_number);

-- A key can be used, and revoked once. Nothing else about it changes, and a revoked key stays exactly as it was.
CREATE FUNCTION gateway.guard_merchant_api_key() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF OLD.revoked_at IS NOT NULL THEN
        RAISE EXCEPTION 'API key % is revoked, so it cannot change', OLD.key_id USING ERRCODE = 'LG004';
    END IF;
    IF NEW.key_id <> OLD.key_id OR NEW.key_number <> OLD.key_number OR NEW.client_id <> OLD.client_id OR NEW.key_sha256 <> OLD.key_sha256
       OR NEW.hint <> OLD.hint OR NEW.label IS DISTINCT FROM OLD.label OR NEW.created_at <> OLD.created_at
       OR NEW.created_by <> OLD.created_by THEN
        RAISE EXCEPTION 'API key %: only its last use and its revocation can change', OLD.key_id USING ERRCODE = 'LG004';
    END IF;
    IF OLD.last_used_at IS NOT NULL AND (NEW.last_used_at IS NULL OR NEW.last_used_at < OLD.last_used_at) THEN
        RAISE EXCEPTION 'API key %: its last use cannot move back', OLD.key_id USING ERRCODE = 'LG004';
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER merchant_api_key_guard BEFORE UPDATE ON gateway.merchant_api_key
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_merchant_api_key();
CREATE TRIGGER merchant_api_key_no_delete BEFORE DELETE ON gateway.merchant_api_key
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER merchant_api_key_no_truncate BEFORE TRUNCATE ON gateway.merchant_api_key
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();

INSERT INTO ops.schema_migration (version) VALUES ('034_merchants');

COMMIT;
