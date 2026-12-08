-- Refunds, disputes and partial refunds (milestone M3), second part: card disputes arrive. When a customer's bank disputes a
-- card payment, the card network takes the disputed amount back from the processor at once and tells the gateway, which
-- records the dispute; the merchant, already paid for the order, owes the amount while the dispute runs. The database holds
-- the rules that keep the money right, whatever the code does: a dispute is for a card payment the processor took and kept,
-- of an order the merchant was paid for, by the same merchant, in the payment's currency and for no more than was taken; a
-- payment is disputed once; and a disputed payment is never also refunded by the merchant or given back in full by the
-- gateway. A dispute's history is append-only. What can happen to an open dispute (the merchant's answer, the network's
-- decision) comes with the next part. One transaction; records itself in ops.schema_migration.

BEGIN;

CREATE TABLE gateway.card_dispute_status (
    status TEXT PRIMARY KEY,
    is_terminal BOOLEAN NOT NULL
);

INSERT INTO gateway.card_dispute_status (status, is_terminal) VALUES ('OPEN', FALSE);

-- The steps a dispute may take. None yet: the merchant's answer and the network's decision come with the next part.
CREATE TABLE gateway.card_dispute_transition (
    from_status TEXT NOT NULL REFERENCES gateway.card_dispute_status (status),
    to_status TEXT NOT NULL REFERENCES gateway.card_dispute_status (status),
    PRIMARY KEY (from_status, to_status)
);

CREATE TABLE gateway.card_dispute (
    dispute_id UUID PRIMARY KEY,
    order_id UUID NOT NULL REFERENCES gateway.payment_order (order_id),
    -- A payment is disputed once.
    attempt_id UUID NOT NULL UNIQUE REFERENCES gateway.payment_attempt (attempt_id),
    client_id TEXT NOT NULL REFERENCES gateway.api_client (client_id),
    -- The card network's identifier for the dispute, which the ledger and the daily report use.
    network_case_id TEXT NOT NULL UNIQUE CHECK (network_case_id ~ '^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$'),
    amount_asset_key TEXT NOT NULL REFERENCES gateway.asset (asset_key),
    amount NUMERIC(38, 18) NOT NULL CHECK (amount > 0),
    reason TEXT NOT NULL CHECK (reason IN ('FRAUD', 'NOT_RECEIVED', 'NOT_AS_DESCRIBED', 'DUPLICATE', 'CREDIT_NOT_PROCESSED', 'OTHER')),
    status TEXT NOT NULL REFERENCES gateway.card_dispute_status (status),
    -- When the network opened the dispute and took the money, and its deadline for the merchant's answer (its clock).
    opened_at TIMESTAMPTZ NOT NULL,
    respond_by TIMESTAMPTZ NOT NULL,
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    row_version INTEGER NOT NULL CHECK (row_version >= 1),
    CONSTRAINT ck_card_dispute_respond_by CHECK (respond_by > opened_at)
);

CREATE INDEX ix_card_dispute_order ON gateway.card_dispute (order_id, created_at);
CREATE INDEX ix_card_dispute_client ON gateway.card_dispute (client_id, created_at);
CREATE INDEX ix_card_dispute_opened_at ON gateway.card_dispute (opened_at);

-- A network's notice is matched to the payment by the reference the network gave when it approved it.
CREATE INDEX ix_payment_attempt_captured_rail_reference ON gateway.payment_attempt (method, rail_reference)
    WHERE status IN ('CAPTURED', 'REFUNDED');

CREATE TABLE gateway.card_dispute_event (
    dispute_id UUID NOT NULL REFERENCES gateway.card_dispute (dispute_id),
    sequence INTEGER NOT NULL CHECK (sequence >= 1),
    from_status TEXT,
    to_status TEXT NOT NULL REFERENCES gateway.card_dispute_status (status),
    occurred_at TIMESTAMPTZ NOT NULL,
    reason TEXT NOT NULL CHECK (reason ~ '^[A-Z][A-Z0-9_]{1,63}$'),
    PRIMARY KEY (dispute_id, sequence),
    CONSTRAINT ck_card_dispute_event_first CHECK ((sequence = 1) = (from_status IS NULL)),
    CONSTRAINT fk_card_dispute_event_transition FOREIGN KEY (from_status, to_status)
        REFERENCES gateway.card_dispute_transition (from_status, to_status)
);

-- A new dispute is for a card payment the processor took and kept (not one it already gave back in full), of an order the
-- merchant was paid for, by the same merchant, in the payment's currency and for no more than was taken. The payment's row
-- is locked first, as a new refund of it locks it, so a dispute and a refund of one payment are decided one at a time.
CREATE FUNCTION gateway.guard_new_card_dispute() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    taken RECORD;
BEGIN
    SELECT order_id, client_id, method, amount_asset_key, amount, status INTO taken
      FROM gateway.payment_attempt
     WHERE attempt_id = NEW.attempt_id
       FOR UPDATE;

    IF NOT FOUND OR taken.method <> 'CARD' OR taken.status <> 'CAPTURED' OR taken.order_id <> NEW.order_id
       OR taken.client_id <> NEW.client_id THEN
        RAISE EXCEPTION 'dispute % is not for a card payment of order % that the processor took and kept', NEW.dispute_id, NEW.order_id
            USING ERRCODE = 'DP003';
    END IF;

    IF taken.amount_asset_key <> NEW.amount_asset_key OR NEW.amount > taken.amount THEN
        RAISE EXCEPTION 'dispute % is for % % but the payment was % %', NEW.dispute_id, NEW.amount, NEW.amount_asset_key, taken.amount,
            taken.amount_asset_key
            USING ERRCODE = 'DP003';
    END IF;

    IF NOT EXISTS (SELECT 1 FROM gateway.payment_order WHERE order_id = NEW.order_id AND status = 'COMPLETED') THEN
        RAISE EXCEPTION 'order % is not completed: a dispute is recorded only for an order the merchant was paid for', NEW.order_id
            USING ERRCODE = 'DP003';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER card_dispute_allowed
    BEFORE INSERT ON gateway.card_dispute
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_new_card_dispute();

-- A payment the customer's bank disputed is not also refunded by the merchant. This runs after merchant_refund_allowed
-- (triggers run in name order), which has locked the payment's row, so the dispute it looks for cannot be on its way in.
CREATE FUNCTION gateway.guard_merchant_refund_not_disputed() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF EXISTS (SELECT 1 FROM gateway.card_dispute WHERE attempt_id = NEW.attempt_id) THEN
        RAISE EXCEPTION 'payment attempt % is disputed and is not refunded by the merchant as well', NEW.attempt_id
            USING ERRCODE = 'RF003';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER merchant_refund_not_disputed
    BEFORE INSERT ON gateway.merchant_refund
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_merchant_refund_not_disputed();

-- Nor is it given back in full by the gateway.
CREATE FUNCTION gateway.guard_attempt_refund_after_dispute() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF EXISTS (SELECT 1 FROM gateway.card_dispute WHERE attempt_id = NEW.attempt_id) THEN
        RAISE EXCEPTION 'payment attempt % is disputed and is not given back in full as well', NEW.attempt_id
            USING ERRCODE = 'DP003';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER payment_attempt_not_refunded_after_dispute
    BEFORE UPDATE ON gateway.payment_attempt
    FOR EACH ROW WHEN (NEW.status = 'REFUNDED' AND OLD.status <> 'REFUNDED')
    EXECUTE FUNCTION gateway.guard_attempt_refund_after_dispute();

-- Each event continues from the one before it.
CREATE FUNCTION gateway.assert_card_dispute_event_continues_history() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    previous RECORD;
BEGIN
    IF NEW.sequence = 1 THEN
        RETURN NEW;
    END IF;

    SELECT sequence, to_status INTO previous
      FROM gateway.card_dispute_event
     WHERE dispute_id = NEW.dispute_id
     ORDER BY sequence DESC
     LIMIT 1;

    IF NOT FOUND OR previous.sequence <> NEW.sequence - 1 OR previous.to_status <> NEW.from_status THEN
        RAISE EXCEPTION 'dispute % event % does not continue from the previous event', NEW.dispute_id, NEW.sequence
            USING ERRCODE = 'DP001';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER card_dispute_event_continues_history
    BEFORE INSERT ON gateway.card_dispute_event
    FOR EACH ROW EXECUTE FUNCTION gateway.assert_card_dispute_event_continues_history();

-- At commit, a new dispute's status is where its history ends. (A dispute's status cannot change yet; the next part, which
-- lets it, checks changes too.)
CREATE FUNCTION gateway.assert_card_dispute_matches_history() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    last_status TEXT;
BEGIN
    SELECT to_status INTO last_status
      FROM gateway.card_dispute_event
     WHERE dispute_id = NEW.dispute_id
     ORDER BY sequence DESC
     LIMIT 1;

    IF last_status IS DISTINCT FROM NEW.status THEN
        RAISE EXCEPTION 'dispute % is % but its history ends at %', NEW.dispute_id, NEW.status, last_status
            USING ERRCODE = 'DP001';
    END IF;

    RETURN NULL;
END $$;

CREATE CONSTRAINT TRIGGER card_dispute_matches_history
    AFTER INSERT ON gateway.card_dispute
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION gateway.assert_card_dispute_matches_history();

-- What a dispute is never changes, and each change raises the version by one.
CREATE FUNCTION gateway.guard_card_dispute() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.dispute_id <> OLD.dispute_id OR NEW.order_id <> OLD.order_id OR NEW.attempt_id <> OLD.attempt_id
       OR NEW.client_id <> OLD.client_id OR NEW.network_case_id <> OLD.network_case_id
       OR NEW.amount_asset_key <> OLD.amount_asset_key OR NEW.amount <> OLD.amount OR NEW.reason <> OLD.reason
       OR NEW.opened_at <> OLD.opened_at OR NEW.respond_by <> OLD.respond_by OR NEW.created_at <> OLD.created_at THEN
        RAISE EXCEPTION 'what a dispute is never changes' USING ERRCODE = 'DP002';
    END IF;

    IF NEW.row_version <> OLD.row_version + 1 THEN
        RAISE EXCEPTION 'dispute % changed without raising its version by one', OLD.dispute_id USING ERRCODE = 'DP002';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER card_dispute_guard
    BEFORE UPDATE ON gateway.card_dispute
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_card_dispute();

-- Disputes and their history are evidence: never deleted, and events never changed.
CREATE TRIGGER card_dispute_no_delete BEFORE DELETE ON gateway.card_dispute
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER card_dispute_no_truncate BEFORE TRUNCATE ON gateway.card_dispute
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER card_dispute_event_append_only BEFORE UPDATE OR DELETE ON gateway.card_dispute_event
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER card_dispute_event_no_truncate BEFORE TRUNCATE ON gateway.card_dispute_event
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();

INSERT INTO ops.schema_migration (version) VALUES ('025_card_disputes');

COMMIT;
