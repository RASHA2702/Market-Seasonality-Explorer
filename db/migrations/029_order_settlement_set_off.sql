-- What merchants owe (milestone M4), fourth part, step 2: what a merchant owes the gateway for refunds and card disputes is taken
-- out of its card and UPI settlements. When an order falls due to be paid, the gateway decides once how much of the stablecoins it
-- would send go to the merchant's debt in the currency the customer paid (at the payment's market rate, never more than the
-- merchant is owed or would be sent), writes that down on the order as set_off, and sends only the rest. A decision that takes
-- nothing is written down too, so a send repeated after a failure always sends the same amount. A settlement taken whole leaves
-- nothing to send: the order goes straight from CRYPTO_PURCHASED to COMPLETED.
--
-- The database holds the rules that keep this right, whatever the code does: the set-off is written once, only while the order
-- waits to be sent, in the order's own two assets, and never more than the merchant would be sent (OR009); an order is sent only
-- after its set-off is decided, for exactly what is left, and is completed without a send only when the set-off took everything,
-- and not before the merchant fell due (OR010). An order sent before this migration has no set-off and is left as it is.
-- One transaction; records itself in ops.schema_migration.

BEGIN;

ALTER TABLE gateway.payment_order ADD COLUMN set_off JSONB;

-- A missing part reads as NULL, which a check would let through, so each test says false for it.
ALTER TABLE gateway.payment_order ADD CONSTRAINT ck_payment_order_set_off_shape CHECK (
    set_off IS NULL OR coalesce(
        jsonb_typeof(set_off) = 'object'
        AND jsonb_typeof(set_off -> 'repaid') = 'object'
        AND jsonb_typeof(set_off -> 'taken') = 'object'
        AND jsonb_typeof(set_off -> 'rate') = 'string'
        AND jsonb_typeof(set_off -> 'decidedAt') = 'string', FALSE));

-- A settlement taken whole for what the merchant owed leaves nothing to send.
INSERT INTO gateway.order_transition (from_status, to_status) VALUES ('CRYPTO_PURCHASED', 'COMPLETED');

-- Written once, while the order waits to be sent, in the order's own assets, and never more than the merchant would be sent.
CREATE FUNCTION gateway.guard_order_set_off() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    source_asset TEXT;
    destination_asset TEXT;
    destination NUMERIC;
    repaid NUMERIC;
    taken NUMERIC;
BEGIN
    IF TG_OP = 'INSERT' THEN
        IF NEW.set_off IS NOT NULL THEN
            RAISE EXCEPTION 'order %: a set-off is decided when the merchant falls due to be paid, not when the order is made', NEW.order_id
                USING ERRCODE = 'OR009';
        END IF;

        RETURN NEW;
    END IF;

    IF OLD.set_off IS NOT NULL AND NEW.set_off IS DISTINCT FROM OLD.set_off THEN
        RAISE EXCEPTION 'order %: what was taken out of its settlement for what the merchant owed never changes', OLD.order_id
            USING ERRCODE = 'OR009';
    END IF;

    IF OLD.set_off IS NULL AND NEW.set_off IS NOT NULL THEN
        IF NOT (OLD.status = 'CRYPTO_PURCHASED' AND NEW.status IN ('CRYPTO_PURCHASED', 'COMPLETED')) THEN
            RAISE EXCEPTION 'order %: a set-off is decided only while the order waits to be sent', OLD.order_id
                USING ERRCODE = 'OR009';
        END IF;

        SELECT q.source_asset_key, q.destination_asset_key, q.destination_amount
          INTO source_asset, destination_asset, destination
          FROM gateway.quote q
         WHERE q.quote_id = NEW.quote_id;

        IF NEW.set_off -> 'repaid' ->> 'asset' IS DISTINCT FROM source_asset
           OR NEW.set_off -> 'taken' ->> 'asset' IS DISTINCT FROM destination_asset THEN
            RAISE EXCEPTION 'order %: a set-off repays a debt in the currency the customer paid (%) with the settlement''s own asset (%)',
                OLD.order_id, source_asset, destination_asset
                USING ERRCODE = 'OR009';
        END IF;

        repaid := (NEW.set_off -> 'repaid' ->> 'amount')::NUMERIC;
        taken := (NEW.set_off -> 'taken' ->> 'amount')::NUMERIC;
        IF repaid < 0 OR taken < 0 OR (repaid > 0) <> (taken > 0) THEN
            RAISE EXCEPTION 'order %: a set-off either takes crypto and repays a debt, or does neither', OLD.order_id
                USING ERRCODE = 'OR009';
        END IF;

        IF taken > destination THEN
            RAISE EXCEPTION 'order %: a set-off takes % but the merchant would be sent only %', OLD.order_id, taken, destination
                USING ERRCODE = 'OR009';
        END IF;
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER payment_order_set_off
    BEFORE INSERT OR UPDATE ON gateway.payment_order
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_order_set_off();

-- The step that sends the stablecoins, or that closes an order without a send, follows the set-off. The order's row is updated
-- before its new events are written, in the same transaction, so the set-off is already there when the event arrives.
CREATE FUNCTION gateway.guard_order_event_set_off() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    the_set_off JSONB;
    the_transfer JSONB;
    due TIMESTAMPTZ;
    destination NUMERIC;
    taken NUMERIC;
BEGIN
    IF NOT (NEW.from_status = 'CRYPTO_PURCHASED' AND NEW.to_status IN ('CRYPTO_SENT', 'COMPLETED')) THEN
        RETURN NEW;
    END IF;

    SELECT o.set_off, o.transfer, o.settlement_due_at, q.destination_amount
      INTO the_set_off, the_transfer, due, destination
      FROM gateway.payment_order o
      JOIN gateway.quote q ON q.quote_id = o.quote_id
     WHERE o.order_id = NEW.order_id;

    IF the_set_off IS NULL THEN
        RAISE EXCEPTION 'order %: what the merchant owes is decided before its settlement is sent or closed', NEW.order_id
            USING ERRCODE = 'OR010';
    END IF;

    taken := (the_set_off -> 'taken' ->> 'amount')::NUMERIC;
    IF NEW.to_status = 'CRYPTO_SENT' THEN
        IF the_transfer IS NULL OR (the_transfer -> 'amount' ->> 'amount')::NUMERIC <> destination - taken THEN
            RAISE EXCEPTION 'order %: the transfer must send %, what is left after the set-off', NEW.order_id, destination - taken
                USING ERRCODE = 'OR010';
        END IF;

        RETURN NEW;
    END IF;

    IF taken <> destination OR the_transfer IS NOT NULL THEN
        RAISE EXCEPTION 'order %: an order is completed without a send only when its whole settlement was taken for what the merchant owed',
            NEW.order_id
            USING ERRCODE = 'OR010';
    END IF;

    -- An order with no time (bought before payout schedules) is not held back: the comparison with nothing is not true.
    IF NEW.occurred_at < due THEN
        RAISE EXCEPTION 'order % is closed at %, before its merchant falls due to be paid at %', NEW.order_id, NEW.occurred_at, due
            USING ERRCODE = 'OR010';
    END IF;

    RETURN NEW;
END $$;

-- Named to run after order_event_settlement_due (triggers run in name order), so a send before its time is refused as that (OR005).
CREATE TRIGGER order_event_upholds_set_off
    BEFORE INSERT ON gateway.order_event
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_order_event_set_off();

INSERT INTO ops.schema_migration (version) VALUES ('029_order_settlement_set_off');

COMMIT;
