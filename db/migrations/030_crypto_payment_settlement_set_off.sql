-- What merchants owe (milestone M4), fourth part, step 3: what a merchant owes the gateway for refunds and card disputes is also taken
-- out of its payments made in a stablecoin. When a payment falls due to be paid, the gateway decides once how much of the stablecoin
-- it would send goes to the merchant's debt in the currency the payment was priced in (at the payment's market rate, never more than
-- the merchant owes or would be sent), writes that down on the payment as set_off, and sends only the rest. A decision that takes
-- nothing is written down too, so a send repeated after a failure always sends the same amount. A settlement taken whole leaves
-- nothing to send: the payment goes straight from READY_TO_SETTLE to COMPLETED. It is the same rule as migration 029 makes for
-- orders paid by card or UPI, with the same two guards under their own codes.
--
-- The database holds the rules that keep this right, whatever the code does: the set-off is written once, only while the payment is
-- ready to settle, in the payment's own two assets, and never more than the merchant would be sent (OR011); a payment is sent only
-- after its set-off is decided, for exactly what is left, and is completed without a send only when the set-off took everything, and
-- not before the merchant fell due (OR012). Only a payment settled in the stablecoin has a set-off: one paid out in rupees is sold
-- and paid as before. A payment sent before this migration has no set-off and is left as it is. One transaction; records itself in
-- ops.schema_migration.

BEGIN;

ALTER TABLE gateway.crypto_payment ADD COLUMN set_off JSONB;

-- A payment paid out in rupees has nothing in the stablecoin to take a debt from.
ALTER TABLE gateway.crypto_payment ADD CONSTRAINT ck_crypto_payment_set_off_only_for_stablecoin
    CHECK (set_off IS NULL OR settlement_kind = 'STABLECOIN');

-- A missing part reads as NULL, which a check would let through, so each test says false for it.
ALTER TABLE gateway.crypto_payment ADD CONSTRAINT ck_crypto_payment_set_off_shape CHECK (
    set_off IS NULL OR coalesce(
        jsonb_typeof(set_off) = 'object'
        AND jsonb_typeof(set_off -> 'repaid') = 'object'
        AND jsonb_typeof(set_off -> 'taken') = 'object'
        AND jsonb_typeof(set_off -> 'rate') = 'string'
        AND jsonb_typeof(set_off -> 'decidedAt') = 'string', FALSE));

-- A settlement taken whole for what the merchant owed leaves nothing to send.
INSERT INTO gateway.crypto_payment_transition (from_status, to_status) VALUES ('READY_TO_SETTLE', 'COMPLETED');

-- Written once, while the payment is ready to settle, in the payment's own assets, and never more than the merchant would be sent.
CREATE FUNCTION gateway.guard_crypto_payment_set_off() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    repaid NUMERIC;
    taken NUMERIC;
BEGIN
    IF TG_OP = 'INSERT' THEN
        IF NEW.set_off IS NOT NULL THEN
            RAISE EXCEPTION 'crypto payment %: a set-off is decided when the merchant falls due to be paid, not when the payment is made', NEW.payment_id
                USING ERRCODE = 'OR011';
        END IF;

        RETURN NEW;
    END IF;

    IF OLD.set_off IS NOT NULL AND NEW.set_off IS DISTINCT FROM OLD.set_off THEN
        RAISE EXCEPTION 'crypto payment %: what was taken out of its settlement for what the merchant owed never changes', OLD.payment_id
            USING ERRCODE = 'OR011';
    END IF;

    IF OLD.set_off IS NULL AND NEW.set_off IS NOT NULL THEN
        IF NOT (OLD.status = 'READY_TO_SETTLE' AND NEW.status IN ('READY_TO_SETTLE', 'COMPLETED')) THEN
            RAISE EXCEPTION 'crypto payment %: a set-off is decided only while the payment is ready to settle', OLD.payment_id
                USING ERRCODE = 'OR011';
        END IF;

        IF NEW.set_off -> 'repaid' ->> 'asset' IS DISTINCT FROM NEW.price_asset_key
           OR NEW.set_off -> 'taken' ->> 'asset' IS DISTINCT FROM NEW.pay_asset_key THEN
            RAISE EXCEPTION 'crypto payment %: a set-off repays a debt in the currency the payment was priced in (%) with the settlement''s own asset (%)',
                OLD.payment_id, NEW.price_asset_key, NEW.pay_asset_key
                USING ERRCODE = 'OR011';
        END IF;

        repaid := (NEW.set_off -> 'repaid' ->> 'amount')::NUMERIC;
        taken := (NEW.set_off -> 'taken' ->> 'amount')::NUMERIC;
        IF repaid < 0 OR taken < 0 OR (repaid > 0) <> (taken > 0) THEN
            RAISE EXCEPTION 'crypto payment %: a set-off either takes crypto and repays a debt, or does neither', OLD.payment_id
                USING ERRCODE = 'OR011';
        END IF;

        IF taken > NEW.settlement_amount THEN
            RAISE EXCEPTION 'crypto payment %: a set-off takes % but the merchant would be sent only %', OLD.payment_id, taken, NEW.settlement_amount
                USING ERRCODE = 'OR011';
        END IF;
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER crypto_payment_set_off
    BEFORE INSERT OR UPDATE ON gateway.crypto_payment
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_crypto_payment_set_off();

-- The step that sends the stablecoin, or that closes a payment without a send, follows the set-off. The payment's row is updated
-- before its new events are written, in the same transaction, so the set-off is already there when the event arrives.
CREATE FUNCTION gateway.guard_crypto_payment_event_set_off() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    the_set_off JSONB;
    the_transfer JSONB;
    due TIMESTAMPTZ;
    settlement NUMERIC;
    taken NUMERIC;
BEGIN
    IF NOT (NEW.from_status = 'READY_TO_SETTLE' AND NEW.to_status IN ('SETTLEMENT_SENT', 'COMPLETED')) THEN
        RETURN NEW;
    END IF;

    SELECT p.set_off, p.settlement_transfer, p.settlement_due_at, p.settlement_amount
      INTO the_set_off, the_transfer, due, settlement
      FROM gateway.crypto_payment p
     WHERE p.payment_id = NEW.payment_id;

    IF the_set_off IS NULL THEN
        RAISE EXCEPTION 'crypto payment %: what the merchant owes is decided before its settlement is sent or closed', NEW.payment_id
            USING ERRCODE = 'OR012';
    END IF;

    taken := (the_set_off -> 'taken' ->> 'amount')::NUMERIC;
    IF NEW.to_status = 'SETTLEMENT_SENT' THEN
        IF the_transfer IS NULL OR (the_transfer -> 'amount' ->> 'amount')::NUMERIC <> settlement - taken THEN
            RAISE EXCEPTION 'crypto payment %: the transfer must send %, what is left after the set-off', NEW.payment_id, settlement - taken
                USING ERRCODE = 'OR012';
        END IF;

        RETURN NEW;
    END IF;

    IF taken <> settlement OR the_transfer IS NOT NULL THEN
        RAISE EXCEPTION 'crypto payment %: a payment is completed without a send only when its whole settlement was taken for what the merchant owed',
            NEW.payment_id
            USING ERRCODE = 'OR012';
    END IF;

    -- As for a send (OR008), a payment is closed only once a time is fixed for its merchant to fall due, and no earlier than it.
    IF due IS NULL THEN
        RAISE EXCEPTION 'crypto payment % is closed, but no time is fixed for its merchant to fall due to be paid', NEW.payment_id
            USING ERRCODE = 'OR012';
    END IF;

    IF NEW.occurred_at < due THEN
        RAISE EXCEPTION 'crypto payment % is closed at %, before its merchant falls due to be paid at %', NEW.payment_id, NEW.occurred_at, due
            USING ERRCODE = 'OR012';
    END IF;

    RETURN NEW;
END $$;

-- Named to run after crypto_payment_event_settlement_due (triggers run in name order), so a send before its time is refused as that (OR008).
CREATE TRIGGER crypto_payment_event_upholds_set_off
    BEFORE INSERT ON gateway.crypto_payment_event
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_crypto_payment_event_set_off();

INSERT INTO ops.schema_migration (version) VALUES ('030_crypto_payment_settlement_set_off');

COMMIT;
