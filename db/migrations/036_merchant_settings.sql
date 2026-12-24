-- What merchants set themselves (milestone M6): where their notifications go and what those are signed with, and where the checkout
-- sends their customers back to. One transaction; records itself in ops.schema_migration.
--
-- A URL is kept in plain ASCII, so that a name that only looks like another one is seen for what it is.

BEGIN;

ALTER TABLE gateway.merchant
    ADD COLUMN return_url TEXT CHECK (return_url ~ '^https?://[!-~]+$' AND length(return_url) <= 1000);

ALTER TABLE gateway.merchant_action
    DROP CONSTRAINT merchant_action_action_check,
    DROP CONSTRAINT ck_merchant_action_reason,
    ADD CONSTRAINT merchant_action_action_check CHECK (action IN (
        'OPENED', 'ACTIVATED', 'SUSPENDED', 'RESUMED', 'RENAMED', 'TIER_CHANGED', 'TERMS_CHANGED', 'KEY_CREATED', 'KEY_REVOKED',
        'INVITED', 'SIGN_IN_SET', 'SIGN_IN_REMOVED', 'WEBHOOK_SET', 'WEBHOOK_SECRET_REPLACED', 'WEBHOOK_REMOVED', 'RETURN_URL_SET',
        'RETURN_URL_REMOVED')),
    -- Staff always say why. A merchant need not, for what it does itself.
    ADD CONSTRAINT ck_merchant_action_reason CHECK (
        btrim(coalesce(reason, '')) <> ''
        OR (actor = client_id AND action IN (
            'KEY_CREATED', 'KEY_REVOKED', 'SIGN_IN_SET', 'WEBHOOK_SET', 'WEBHOOK_SECRET_REPLACED', 'WEBHOOK_REMOVED', 'RETURN_URL_SET',
            'RETURN_URL_REMOVED')));

-- Where each merchant's notifications go, and what they are signed with. It has one at most. When either changes, the row in force ends
-- and another begins, so that it is known when the merchant had which. What has ended keeps neither the URL, which can be a password in
-- all but name, nor the secret; the site it was on is in the merchant's history.
CREATE TABLE gateway.merchant_webhook (
    webhook_id UUID PRIMARY KEY,
    client_id TEXT NOT NULL REFERENCES gateway.merchant (client_id),
    url TEXT CHECK (url ~ '^https?://[!-~]+$' AND length(url) <= 1000),
    -- Cannot be stored as it is: an encrypted text has a form of its own.
    secret TEXT CHECK (secret ~ '^v1\.[0-9a-f]{8}\.[A-Za-z0-9_-]{38,}$'),
    set_at TIMESTAMPTZ NOT NULL,
    -- When the secret was made. It stays in use when only the URL changes.
    secret_set_at TIMESTAMPTZ NOT NULL,
    ended_at TIMESTAMPTZ,
    CONSTRAINT ck_merchant_webhook_contents CHECK (
        (url IS NULL) = (ended_at IS NOT NULL) AND (secret IS NULL) = (ended_at IS NOT NULL)),
    CONSTRAINT ck_merchant_webhook_times CHECK (secret_set_at <= set_at)
);
CREATE UNIQUE INDEX uq_merchant_webhook_active ON gateway.merchant_webhook (client_id) WHERE ended_at IS NULL;

CREATE FUNCTION gateway.guard_merchant_webhook() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF OLD.ended_at IS NOT NULL THEN
        RAISE EXCEPTION 'merchant webhook % has ended, so it cannot change', OLD.webhook_id USING ERRCODE = 'LG004';
    END IF;
    IF (NEW.webhook_id, NEW.client_id, NEW.set_at, NEW.secret_set_at)
          IS DISTINCT FROM (OLD.webhook_id, OLD.client_id, OLD.set_at, OLD.secret_set_at)
       OR (NEW.ended_at IS NULL AND NEW.url IS DISTINCT FROM OLD.url) THEN
        RAISE EXCEPTION 'merchant webhook %: it can only end, or have its secret encrypted again', OLD.webhook_id USING ERRCODE = 'LG004';
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER merchant_webhook_guard BEFORE UPDATE ON gateway.merchant_webhook
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_merchant_webhook();
CREATE TRIGGER merchant_webhook_no_delete BEFORE DELETE ON gateway.merchant_webhook
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER merchant_webhook_no_truncate BEFORE TRUNCATE ON gateway.merchant_webhook
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();

INSERT INTO ops.schema_migration (version) VALUES ('036_merchant_settings');

COMMIT;
