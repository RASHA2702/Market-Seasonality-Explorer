-- The PIN that people pay with, and the phones that open a wallet with it (wallet, step 4). One transaction; records itself in
-- ops.schema_migration.
--
-- Of a PIN there is a hash here, encrypted with the gateway's key for secrets, which is not in the database. The hash alone would not do:
-- there are only a million PINs, and whoever has a copy of the database could try them all. Of the secret that a phone keeps there is the
-- SHA-256.

BEGIN;

ALTER TABLE wallet.holder
    ADD COLUMN pin TEXT CHECK (pin ~ '^v1\.[0-9a-f]{8}\.[A-Za-z0-9_-]{38,}$'),
    ADD COLUMN pin_chosen_at TIMESTAMPTZ,
    ADD COLUMN wrong_pins INTEGER NOT NULL DEFAULT 0 CHECK (wrong_pins >= 0),
    ADD COLUMN pin_blocked_at TIMESTAMPTZ,
    ADD CONSTRAINT ck_holder_pin CHECK (
        (pin IS NULL) = (pin_chosen_at IS NULL)
        AND (pin IS NOT NULL OR wrong_pins = 0)
        AND (pin_blocked_at IS NULL OR wrong_pins > 0));

CREATE OR REPLACE FUNCTION wallet.guard_holder() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF (NEW.wallet_id, NEW.signed_up_at) IS DISTINCT FROM (OLD.wallet_id, OLD.signed_up_at) THEN
        RAISE EXCEPTION 'wallet % stays with the person who signed up for it', OLD.wallet_id USING ERRCODE = 'WA006';
    END IF;

    IF NEW.row_version <> OLD.row_version + 1 THEN
        RAISE EXCEPTION 'the person with wallet % was changed by somebody else in the meantime', OLD.wallet_id USING ERRCODE = 'WA006';
    END IF;

    IF NEW.frozen_by_holder_at <> OLD.frozen_by_holder_at OR NEW.frozen_by_staff_at <> OLD.frozen_by_staff_at THEN
        RAISE EXCEPTION 'wallet %: a freeze keeps the time it was made at', OLD.wallet_id USING ERRCODE = 'WA006';
    END IF;

    IF NEW.sign_outs < OLD.sign_outs
       OR (NEW.sign_outs = OLD.sign_outs
           AND ((OLD.frozen_by_holder_at IS NULL AND NEW.frozen_by_holder_at IS NOT NULL)
                OR (OLD.frozen_by_staff_at IS NULL AND NEW.frozen_by_staff_at IS NOT NULL))) THEN
        RAISE EXCEPTION 'wallet %: a freeze signs everybody out', OLD.wallet_id USING ERRCODE = 'WA006';
    END IF;

    -- What helps against a PIN that is blocked is another PIN, and nothing else.
    IF OLD.pin_blocked_at IS NOT NULL AND NEW.pin_chosen_at IS NOT DISTINCT FROM OLD.pin_chosen_at
       AND (NEW.wrong_pins, NEW.pin_blocked_at) IS DISTINCT FROM (OLD.wrong_pins, OLD.pin_blocked_at) THEN
        RAISE EXCEPTION 'wallet %: a PIN that is blocked stays blocked', OLD.wallet_id USING ERRCODE = 'WA013';
    END IF;

    RETURN NEW;
END $$;

-- A phone that opens the wallet with the PIN alone. What the history says about it stays when the phone is forgotten; the phone does not.
CREATE TABLE wallet.phone (
    phone_id UUID PRIMARY KEY,
    -- The order they were remembered in, also between two at the same instant.
    phone_number BIGINT GENERATED ALWAYS AS IDENTITY UNIQUE,
    wallet_id UUID NOT NULL REFERENCES wallet.holder (wallet_id),
    secret_sha256 BYTEA NOT NULL UNIQUE CHECK (length(secret_sha256) = 32),
    remembered_at TIMESTAMPTZ NOT NULL
);
CREATE INDEX ix_phone_wallet ON wallet.phone (wallet_id);

-- A phone without a PIN that works would open nothing. The person's row is locked, so that no phone gets past a freeze that comes at the same
-- moment: either the freeze finds it, or it waits until the freeze is done.
CREATE FUNCTION wallet.guard_phone() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'UPDATE' THEN
        RAISE EXCEPTION 'phone %: a phone is remembered or forgotten, never changed', OLD.phone_id USING ERRCODE = 'WA013';
    END IF;

    PERFORM FROM wallet.holder WHERE wallet_id = NEW.wallet_id AND pin IS NOT NULL AND pin_blocked_at IS NULL FOR SHARE;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'wallet %: without a PIN that works no phone is remembered', NEW.wallet_id USING ERRCODE = 'WA013';
    END IF;

    RETURN NEW;
END $$;
CREATE TRIGGER phone_guard BEFORE INSERT OR UPDATE ON wallet.phone
    FOR EACH ROW EXECUTE FUNCTION wallet.guard_phone();

-- Whoever signs everybody out, by freezing the wallet, forgets every phone too. Looked at when the transaction ends, because it does both.
CREATE FUNCTION wallet.assert_phones_are_forgotten() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF EXISTS (SELECT FROM wallet.phone WHERE wallet_id = NEW.wallet_id) THEN
        RAISE EXCEPTION 'wallet %: a phone is remembered although everybody was signed out', NEW.wallet_id USING ERRCODE = 'WA013';
    END IF;

    RETURN NULL;
END $$;
CREATE CONSTRAINT TRIGGER holder_phones_are_forgotten AFTER UPDATE ON wallet.holder
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW WHEN (NEW.sign_outs > OLD.sign_outs) EXECUTE FUNCTION wallet.assert_phones_are_forgotten();

-- What a person does with their PIN and their phones is in their history. Staff do none of it.
ALTER TABLE wallet.holder_action
    DROP CONSTRAINT ck_holder_action_who,
    ADD CONSTRAINT ck_holder_action_who CHECK (CASE
        WHEN action IN ('SIGNED_UP', 'PAPERS_NOT_ACCEPTED', 'PIN_CHOSEN', 'PIN_BLOCKED', 'PHONE_REMEMBERED', 'PHONE_FORGOTTEN')
            THEN reviewer IS NULL AND check_id IS NULL
        WHEN action = 'PAPERS_SENT' THEN reviewer IS NULL AND check_id IS NOT NULL
        WHEN action IN ('PAPERS_APPROVED', 'PAPERS_REJECTED', 'APPROVAL_REVOKED') THEN reviewer IS NOT NULL AND check_id IS NOT NULL
        WHEN action IN ('FROZEN', 'FREEZE_LIFTED') THEN check_id IS NULL
        ELSE FALSE END);

INSERT INTO ops.schema_migration (version) VALUES ('047_wallet_pin');

COMMIT;
