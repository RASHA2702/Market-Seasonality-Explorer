-- Payout schedule (milestone M4), third part, step 3: a payment made in a stablecoin waits for its settlement time. When the
-- gateway first finds a payment ready to settle, it writes down when the merchant falls due to be paid (the merchant's payout
-- schedule applied to that moment), books what is held for the merchant, and sends the stablecoin no earlier. The database holds
-- the rules that keep this right, whatever the code does: the time belongs to a payment settled in the stablecoin (a merchant paid
-- in rupees is sold and paid out as before); it is set once, while the payment is ready to settle, and never changes (OR006); it is
-- there only on a payment whose history shows it was approved, and is not before that (OR007); and the step that sends the
-- stablecoin needs the time and is dated no earlier than it (OR008). A payment approved before this migration has no time until the
-- gateway first looks at it, which is before it sends anything; one already sent keeps none. One transaction; records itself in
-- ops.schema_migration.

BEGIN;

ALTER TABLE gateway.crypto_payment ADD COLUMN settlement_due_at TIMESTAMPTZ;

-- A payment paid out in rupees is never scheduled: it is sold and paid at once.
ALTER TABLE gateway.crypto_payment ADD CONSTRAINT ck_crypto_payment_due_only_for_stablecoin
    CHECK (settlement_due_at IS NULL OR settlement_kind = 'STABLECOIN');

-- A merchant's next settlement is the earliest due time among its payments still waiting for it.
CREATE INDEX ix_crypto_payment_waiting_settlement ON gateway.crypto_payment (client_id, settlement_due_at)
    WHERE status = 'READY_TO_SETTLE' AND settlement_due_at IS NOT NULL;

-- Set once, while the payment is ready to settle, and never changed.
CREATE FUNCTION gateway.guard_crypto_payment_settlement_due() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF OLD.settlement_due_at IS NOT NULL AND NEW.settlement_due_at IS DISTINCT FROM OLD.settlement_due_at THEN
        RAISE EXCEPTION 'crypto payment %: the time its merchant falls due to be paid never changes', OLD.payment_id
            USING ERRCODE = 'OR006';
    END IF;

    IF OLD.settlement_due_at IS NULL AND NEW.settlement_due_at IS NOT NULL
       AND NOT (OLD.status = 'READY_TO_SETTLE' AND NEW.status = 'READY_TO_SETTLE') THEN
        RAISE EXCEPTION 'crypto payment %: the time its merchant falls due to be paid is set only while it is ready to settle', OLD.payment_id
            USING ERRCODE = 'OR006';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER crypto_payment_settlement_due
    BEFORE UPDATE ON gateway.crypto_payment
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_crypto_payment_settlement_due();

-- At commit, the time agrees with the history: a payment has one only if its history shows it was approved, and it is not before that.
CREATE FUNCTION gateway.check_crypto_payment_settlement_due_agrees_with_history(the_payment UUID) RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    due TIMESTAMPTZ;
    approved_at TIMESTAMPTZ;
BEGIN
    SELECT settlement_due_at INTO due FROM gateway.crypto_payment WHERE payment_id = the_payment;
    IF due IS NULL THEN
        RETURN;
    END IF;

    -- A payment becomes ready to settle once, so its history has one such event.
    SELECT occurred_at INTO approved_at
      FROM gateway.crypto_payment_event
     WHERE payment_id = the_payment AND to_status = 'READY_TO_SETTLE';

    IF NOT FOUND THEN
        RAISE EXCEPTION 'crypto payment % has a time its merchant falls due to be paid, but its history shows it was never ready to settle', the_payment
            USING ERRCODE = 'OR007';
    END IF;

    IF due < approved_at THEN
        RAISE EXCEPTION 'crypto payment % falls due at %, before it was approved at %', the_payment, due, approved_at
            USING ERRCODE = 'OR007';
    END IF;
END $$;

CREATE FUNCTION gateway.assert_crypto_payment_settlement_due_matches_history() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM gateway.check_crypto_payment_settlement_due_agrees_with_history(NEW.payment_id);
    RETURN NULL;
END $$;

CREATE CONSTRAINT TRIGGER crypto_payment_settlement_due_matches_history
    AFTER INSERT OR UPDATE ON gateway.crypto_payment
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION gateway.assert_crypto_payment_settlement_due_matches_history();

-- The stablecoin is sent only once the merchant falls due to be paid, and no earlier than that moment.
CREATE FUNCTION gateway.guard_crypto_payment_event_settlement_due() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    due TIMESTAMPTZ;
BEGIN
    IF NEW.to_status = 'SETTLEMENT_SENT' THEN
        SELECT settlement_due_at INTO due FROM gateway.crypto_payment WHERE payment_id = NEW.payment_id;

        IF due IS NULL THEN
            RAISE EXCEPTION 'crypto payment % is sent, but no time is fixed for its merchant to fall due to be paid', NEW.payment_id
                USING ERRCODE = 'OR008';
        END IF;

        IF NEW.occurred_at < due THEN
            RAISE EXCEPTION 'crypto payment % is sent at %, before its merchant falls due to be paid at %', NEW.payment_id, NEW.occurred_at, due
                USING ERRCODE = 'OR008';
        END IF;
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER crypto_payment_event_settlement_due
    BEFORE INSERT ON gateway.crypto_payment_event
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_crypto_payment_event_settlement_due();

INSERT INTO ops.schema_migration (version) VALUES ('028_crypto_payment_settlement_due');

COMMIT;
