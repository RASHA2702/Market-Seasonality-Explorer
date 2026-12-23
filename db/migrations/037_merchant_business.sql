-- The businesses behind merchants (milestone M6): what each merchant sent to be checked, what the verification company found, and what
-- became of it. One transaction; records itself in ops.schema_migration.
--
-- The verification company holds the papers and the number a business is registered under. The gateway keeps the company's reference and
-- a masked form of the number, and the database refuses any other form, so a whole number can never be stored here by mistake.
-- registered_name and findings are for reviewers only.

BEGIN;

ALTER TABLE gateway.merchant_action
    DROP CONSTRAINT merchant_action_action_check,
    DROP CONSTRAINT ck_merchant_action_reason,
    ADD CONSTRAINT merchant_action_action_check CHECK (action IN (
        'OPENED', 'ACTIVATED', 'SUSPENDED', 'RESUMED', 'RENAMED', 'TIER_CHANGED', 'TERMS_CHANGED', 'KEY_CREATED', 'KEY_REVOKED',
        'INVITED', 'SIGN_IN_SET', 'SIGN_IN_REMOVED', 'WEBHOOK_SET', 'WEBHOOK_SECRET_REPLACED', 'WEBHOOK_REMOVED', 'RETURN_URL_SET',
        'RETURN_URL_REMOVED', 'BUSINESS_SENT', 'BUSINESS_NOT_FOUND', 'BUSINESS_APPROVED', 'BUSINESS_REJECTED',
        'BUSINESS_APPROVAL_REVOKED')),
    -- Staff always say why. A merchant need not, for what it does itself.
    ADD CONSTRAINT ck_merchant_action_reason CHECK (
        btrim(coalesce(reason, '')) <> ''
        OR (actor = client_id AND action IN (
            'KEY_CREATED', 'KEY_REVOKED', 'SIGN_IN_SET', 'WEBHOOK_SET', 'WEBHOOK_SECRET_REPLACED', 'WEBHOOK_REMOVED', 'RETURN_URL_SET',
            'RETURN_URL_REMOVED', 'BUSINESS_SENT', 'BUSINESS_NOT_FOUND')));

CREATE TABLE gateway.merchant_business_check (
    check_id UUID PRIMARY KEY,
    -- The order they were sent in, also between two sent at the same instant. A merchant's last one is the one that counts.
    check_number BIGINT GENERATED ALWAYS AS IDENTITY UNIQUE,
    client_id TEXT NOT NULL REFERENCES gateway.merchant (client_id),
    status TEXT NOT NULL CHECK (status IN ('UNDER_REVIEW', 'APPROVED', 'REJECTED', 'REVOKED')),
    registration TEXT NOT NULL CHECK (registration ~ '^XXXX[0-9A-Z]{4}$'),
    provider TEXT NOT NULL CHECK (btrim(provider) <> '' AND length(provider) <= 64),
    reference TEXT NOT NULL CHECK (btrim(reference) <> '' AND length(reference) <= 128),
    registered_name TEXT NOT NULL CHECK (btrim(registered_name) <> '' AND length(registered_name) <= 200),
    name_match TEXT NOT NULL CHECK (name_match IN ('MATCHED', 'SIMILAR', 'DIFFERENT')),
    findings TEXT[] NOT NULL CHECK (findings <@ ARRAY['OWNER_IN_PUBLIC_OFFICE', 'ADDRESS_NOT_CONFIRMED', 'ON_SANCTIONS_LIST']),
    sent_at TIMESTAMPTZ NOT NULL,
    since TIMESTAMPTZ NOT NULL,
    CONSTRAINT ck_merchant_business_check_times CHECK (since >= sent_at),
    -- A business that is on a sanctions list, or whose owner is, can never be approved.
    CONSTRAINT ck_merchant_business_check_not_blocked CHECK (status IN ('UNDER_REVIEW', 'REJECTED') OR NOT 'ON_SANCTIONS_LIST' = ANY (findings))
);
CREATE INDEX ix_merchant_business_check_client ON gateway.merchant_business_check (client_id, check_number DESC);
-- A merchant sends another only when the last one was refused or its approval was taken back.
CREATE UNIQUE INDEX uq_merchant_business_check_open ON gateway.merchant_business_check (client_id) WHERE status IN ('UNDER_REVIEW', 'APPROVED');

-- A check starts waiting for a reviewer, or approved when there is nothing to look at. After that only a reviewer's decision moves it,
-- and what was found is never edited. An approval can be taken back only from a merchant that is not active and is on the standard
-- limits; its row is locked, so that it cannot become either meanwhile.
CREATE FUNCTION gateway.guard_merchant_business_check() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    merchant_status TEXT;
    merchant_tier TEXT;
BEGIN
    IF TG_OP = 'INSERT' THEN
        IF NOT (NEW.status = 'UNDER_REVIEW' OR (NEW.status = 'APPROVED' AND NEW.name_match = 'MATCHED' AND NEW.findings = '{}')) THEN
            RAISE EXCEPTION 'business check %: it needs a reviewer first', NEW.check_id USING ERRCODE = 'LG004';
        END IF;
        RETURN NEW;
    END IF;
    IF (NEW.check_id, NEW.client_id, NEW.registration, NEW.provider, NEW.reference, NEW.registered_name, NEW.name_match, NEW.findings, NEW.sent_at)
       IS DISTINCT FROM
       (OLD.check_id, OLD.client_id, OLD.registration, OLD.provider, OLD.reference, OLD.registered_name, OLD.name_match, OLD.findings, OLD.sent_at) THEN
        RAISE EXCEPTION 'business check %: only its status can change', OLD.check_id USING ERRCODE = 'LG004';
    END IF;
    IF (OLD.status, NEW.status) NOT IN (('UNDER_REVIEW', 'APPROVED'), ('UNDER_REVIEW', 'REJECTED'), ('APPROVED', 'REVOKED')) THEN
        RAISE EXCEPTION 'business check % cannot go from % to %', OLD.check_id, OLD.status, NEW.status USING ERRCODE = 'LG004';
    END IF;
    IF NEW.status = 'REVOKED' THEN
        SELECT status, tier INTO merchant_status, merchant_tier FROM gateway.merchant WHERE client_id = NEW.client_id FOR SHARE;
        IF merchant_status = 'ACTIVE' OR merchant_tier <> 'STANDARD' THEN
            RAISE EXCEPTION 'business check %: merchant % is active or on the higher limits', OLD.check_id, OLD.client_id USING ERRCODE = 'LG004';
        END IF;
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER merchant_business_check_guard BEFORE INSERT OR UPDATE ON gateway.merchant_business_check
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_merchant_business_check();
CREATE TRIGGER merchant_business_check_no_delete BEFORE DELETE ON gateway.merchant_business_check
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER merchant_business_check_no_truncate BEFORE TRUNCATE ON gateway.merchant_business_check
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();

INSERT INTO ops.schema_migration (version) VALUES ('037_merchant_business');

COMMIT;
