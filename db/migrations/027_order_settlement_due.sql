-- Payout schedule (milestone M4), third part, step 2: a card or UPI payment waits for its settlement time. When the gateway
-- buys the stablecoins an order is worth, it writes down when the merchant falls due to be paid (the merchant's payout schedule
-- applied to the purchase time), and sends the stablecoins no earlier. The database holds the rules that keep this right,
-- whatever the code does: the time is set once, with the purchase, and never changes (OR003); it is there only on an order whose
-- history shows the purchase, and is not before it (OR004); and the step that sends the stablecoins is dated no earlier than it
-- (OR005). An order bought before this migration has no time and is paid at once, as it always was. One transaction; records
-- itself in ops.schema_migration.

BEGIN;

ALTER TABLE gateway.payment_order ADD COLUMN settlement_due_at TIMESTAMPTZ;

-- A merchant's next settlement is the earliest due time among its orders still waiting for it.
CREATE INDEX ix_payment_order_waiting_settlement ON gateway.payment_order (client_id, settlement_due_at)
    WHERE status = 'CRYPTO_PURCHASED' AND settlement_due_at IS NOT NULL;

-- Set once, together with the purchase, and never changed.
CREATE FUNCTION gateway.guard_order_settlement_due() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF OLD.settlement_due_at IS NOT NULL AND NEW.settlement_due_at IS DISTINCT FROM OLD.settlement_due_at THEN
        RAISE EXCEPTION 'order %: the time its merchant falls due to be paid never changes', OLD.order_id
            USING ERRCODE = 'OR003';
    END IF;

    IF OLD.settlement_due_at IS NULL AND NEW.settlement_due_at IS NOT NULL
       AND NOT (OLD.status = 'READY_TO_SETTLE' AND NEW.status = 'CRYPTO_PURCHASED') THEN
        RAISE EXCEPTION 'order %: the time its merchant falls due to be paid is set only when the crypto is bought', OLD.order_id
            USING ERRCODE = 'OR003';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER payment_order_settlement_due
    BEFORE UPDATE ON gateway.payment_order
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_order_settlement_due();

-- At commit, the time agrees with the history: an order has one only if its history shows the purchase, and it is not before it.
CREATE FUNCTION gateway.check_order_settlement_due_agrees_with_history(the_order UUID) RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    due TIMESTAMPTZ;
    purchased_at TIMESTAMPTZ;
BEGIN
    SELECT settlement_due_at INTO due FROM gateway.payment_order WHERE order_id = the_order;
    IF due IS NULL THEN
        RETURN;
    END IF;

    SELECT min(occurred_at) INTO purchased_at
      FROM gateway.order_event
     WHERE order_id = the_order AND to_status = 'CRYPTO_PURCHASED';

    IF purchased_at IS NULL THEN
        RAISE EXCEPTION 'order % has a time its merchant falls due to be paid, but its history shows no purchase', the_order
            USING ERRCODE = 'OR004';
    END IF;

    IF due < purchased_at THEN
        RAISE EXCEPTION 'order % falls due at %, before the crypto was bought at %', the_order, due, purchased_at
            USING ERRCODE = 'OR004';
    END IF;
END $$;

CREATE FUNCTION gateway.assert_order_settlement_due_matches_history() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM gateway.check_order_settlement_due_agrees_with_history(NEW.order_id);
    RETURN NULL;
END $$;

CREATE CONSTRAINT TRIGGER payment_order_settlement_due_matches_history
    AFTER INSERT OR UPDATE ON gateway.payment_order
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION gateway.assert_order_settlement_due_matches_history();

-- The stablecoins are sent no earlier than the merchant falls due to be paid.
CREATE FUNCTION gateway.guard_order_event_settlement_due() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    due TIMESTAMPTZ;
BEGIN
    IF NEW.to_status = 'CRYPTO_SENT' THEN
        SELECT settlement_due_at INTO due FROM gateway.payment_order WHERE order_id = NEW.order_id;
        -- An order with no time (bought before this migration) is not held back: the comparison with nothing is not true.
        IF NEW.occurred_at < due THEN
            RAISE EXCEPTION 'order % is sent at %, before its merchant falls due to be paid at %', NEW.order_id, NEW.occurred_at, due
                USING ERRCODE = 'OR005';
        END IF;
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER order_event_settlement_due
    BEFORE INSERT ON gateway.order_event
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_order_event_settlement_due();

INSERT INTO ops.schema_migration (version) VALUES ('027_order_settlement_due');

COMMIT;
