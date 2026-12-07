-- Refunds, disputes and partial refunds (milestone M3), first part: a merchant refunds all or part of a card or UPI payment
-- after it has been paid for the order. The gateway's processor returns the money to the customer, and the merchant owes it
-- to the gateway from then on. The database holds the rules that keep the money right, whatever the code does: a refund is
-- for a payment the processor took and kept, of an order the merchant was paid for, in the payment's currency, and the
-- refunds of one payment never add up to more than was taken. A refund's history is append-only, and a reason can never
-- hold a card number. One transaction; records itself in ops.schema_migration.

BEGIN;

CREATE TABLE gateway.merchant_refund_status (
    status TEXT PRIMARY KEY,
    is_terminal BOOLEAN NOT NULL
);

INSERT INTO gateway.merchant_refund_status (status, is_terminal) VALUES
    ('PENDING', FALSE),
    ('SUCCEEDED', TRUE);

CREATE TABLE gateway.merchant_refund_transition (
    from_status TEXT NOT NULL REFERENCES gateway.merchant_refund_status (status),
    to_status TEXT NOT NULL REFERENCES gateway.merchant_refund_status (status),
    PRIMARY KEY (from_status, to_status)
);

INSERT INTO gateway.merchant_refund_transition (from_status, to_status) VALUES ('PENDING', 'SUCCEEDED');

CREATE TABLE gateway.merchant_refund (
    refund_id UUID PRIMARY KEY,
    order_id UUID NOT NULL REFERENCES gateway.payment_order (order_id),
    attempt_id UUID NOT NULL REFERENCES gateway.payment_attempt (attempt_id),
    client_id TEXT NOT NULL REFERENCES gateway.api_client (client_id),
    amount_asset_key TEXT NOT NULL REFERENCES gateway.asset (asset_key),
    amount NUMERIC(38, 18) NOT NULL CHECK (amount > 0),
    -- The merchant's own words, kept as evidence: trimmed, at most 500 characters, and never a card number.
    reason TEXT NOT NULL CHECK (
        length(reason) BETWEEN 1 AND 500 AND reason = btrim(reason) AND reason !~ '[0-9]([ -]?[0-9]){12}'),
    -- The processor's identifier for the refund, which the ledger and the daily report use.
    provider_refund_id TEXT NOT NULL UNIQUE CHECK (provider_refund_id ~ '^gp_mrf_[0-9a-f]{32}$'),
    status TEXT NOT NULL REFERENCES gateway.merchant_refund_status (status),
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    refunded_at TIMESTAMPTZ,
    row_version INTEGER NOT NULL CHECK (row_version >= 1),
    -- A refund time comes with a refund that succeeded, and only then.
    CONSTRAINT ck_merchant_refund_refunded CHECK ((status = 'SUCCEEDED') = (refunded_at IS NOT NULL))
);

CREATE INDEX ix_merchant_refund_order ON gateway.merchant_refund (order_id, created_at);
CREATE INDEX ix_merchant_refund_attempt ON gateway.merchant_refund (attempt_id);
CREATE INDEX ix_merchant_refund_client ON gateway.merchant_refund (client_id, amount_asset_key);
CREATE INDEX ix_merchant_refund_pending ON gateway.merchant_refund (created_at) WHERE status = 'PENDING';
CREATE INDEX ix_merchant_refund_refunded_at ON gateway.merchant_refund (refunded_at) WHERE refunded_at IS NOT NULL;

CREATE TABLE gateway.merchant_refund_event (
    refund_id UUID NOT NULL REFERENCES gateway.merchant_refund (refund_id),
    sequence INTEGER NOT NULL CHECK (sequence >= 1),
    from_status TEXT,
    to_status TEXT NOT NULL REFERENCES gateway.merchant_refund_status (status),
    occurred_at TIMESTAMPTZ NOT NULL,
    reason TEXT NOT NULL CHECK (reason ~ '^[A-Z][A-Z0-9_]{1,63}$'),
    PRIMARY KEY (refund_id, sequence),
    CONSTRAINT ck_merchant_refund_event_first CHECK ((sequence = 1) = (from_status IS NULL)),
    CONSTRAINT ck_merchant_refund_event_creation CHECK (sequence <> 1 OR to_status = 'PENDING'),
    CONSTRAINT fk_merchant_refund_event_transition FOREIGN KEY (from_status, to_status)
        REFERENCES gateway.merchant_refund_transition (from_status, to_status)
);

-- A new refund is for a payment the processor took and kept (not one it already gave back in full), of an order the
-- merchant was paid for, by the same merchant and in the payment's currency; and with the refunds already made it comes to
-- no more than was taken. The payment's row is locked first, so refunds of one payment are decided one at a time even
-- when several are made at once.
CREATE FUNCTION gateway.guard_new_merchant_refund() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    taken RECORD;
    already NUMERIC;
BEGIN
    SELECT order_id, client_id, amount_asset_key, amount, status INTO taken
      FROM gateway.payment_attempt
     WHERE attempt_id = NEW.attempt_id
       FOR UPDATE;

    IF NOT FOUND OR taken.status <> 'CAPTURED' OR taken.order_id <> NEW.order_id OR taken.client_id <> NEW.client_id THEN
        RAISE EXCEPTION 'refund % is not for a payment of order % that the processor took and kept', NEW.refund_id, NEW.order_id
            USING ERRCODE = 'RF003';
    END IF;

    IF taken.amount_asset_key <> NEW.amount_asset_key THEN
        RAISE EXCEPTION 'refund % is in % but the payment was taken in %', NEW.refund_id, NEW.amount_asset_key, taken.amount_asset_key
            USING ERRCODE = 'RF003';
    END IF;

    IF NOT EXISTS (SELECT 1 FROM gateway.payment_order WHERE order_id = NEW.order_id AND status = 'COMPLETED') THEN
        RAISE EXCEPTION 'order % is not completed: a merchant refunds only a payment it has been paid for', NEW.order_id
            USING ERRCODE = 'RF003';
    END IF;

    SELECT coalesce(sum(amount), 0) INTO already FROM gateway.merchant_refund WHERE attempt_id = NEW.attempt_id;
    IF already + NEW.amount > taken.amount THEN
        RAISE EXCEPTION 'refunds of payment % would come to % but % was taken', NEW.attempt_id, already + NEW.amount, taken.amount
            USING ERRCODE = 'RF003';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER merchant_refund_allowed
    BEFORE INSERT ON gateway.merchant_refund
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_new_merchant_refund();

-- The other way round: a payment the merchant has refunded any part of is never also given back in full by the gateway.
CREATE FUNCTION gateway.guard_attempt_refund_after_merchant_refunds() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF EXISTS (SELECT 1 FROM gateway.merchant_refund WHERE attempt_id = NEW.attempt_id) THEN
        RAISE EXCEPTION 'payment attempt % has refunds made by the merchant and is not refunded again in full', NEW.attempt_id
            USING ERRCODE = 'RF003';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER payment_attempt_not_refunded_twice
    BEFORE UPDATE ON gateway.payment_attempt
    FOR EACH ROW WHEN (NEW.status = 'REFUNDED' AND OLD.status <> 'REFUNDED')
    EXECUTE FUNCTION gateway.guard_attempt_refund_after_merchant_refunds();

-- Each event continues from the one before it.
CREATE FUNCTION gateway.assert_merchant_refund_event_continues_history() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    previous RECORD;
BEGIN
    IF NEW.sequence = 1 THEN
        RETURN NEW;
    END IF;

    SELECT sequence, to_status INTO previous
      FROM gateway.merchant_refund_event
     WHERE refund_id = NEW.refund_id
     ORDER BY sequence DESC
     LIMIT 1;

    IF NOT FOUND OR previous.sequence <> NEW.sequence - 1 OR previous.to_status <> NEW.from_status THEN
        RAISE EXCEPTION 'refund % event % does not continue from the previous event', NEW.refund_id, NEW.sequence
            USING ERRCODE = 'RF001';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER merchant_refund_event_continues_history
    BEFORE INSERT ON gateway.merchant_refund_event
    FOR EACH ROW EXECUTE FUNCTION gateway.assert_merchant_refund_event_continues_history();

-- At commit, a refund's status is where its history ends.
CREATE FUNCTION gateway.assert_merchant_refund_matches_history() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    last_status TEXT;
BEGIN
    SELECT to_status INTO last_status
      FROM gateway.merchant_refund_event
     WHERE refund_id = NEW.refund_id
     ORDER BY sequence DESC
     LIMIT 1;

    IF last_status IS DISTINCT FROM NEW.status THEN
        RAISE EXCEPTION 'refund % is % but its history ends at %', NEW.refund_id, NEW.status, last_status
            USING ERRCODE = 'RF001';
    END IF;

    RETURN NULL;
END $$;

CREATE CONSTRAINT TRIGGER merchant_refund_matches_history
    AFTER INSERT OR UPDATE ON gateway.merchant_refund
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION gateway.assert_merchant_refund_matches_history();

-- What a refund is never changes, a finished refund is final, and each change raises the version by one.
CREATE FUNCTION gateway.guard_merchant_refund() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.refund_id <> OLD.refund_id OR NEW.order_id <> OLD.order_id OR NEW.attempt_id <> OLD.attempt_id
       OR NEW.client_id <> OLD.client_id OR NEW.amount_asset_key <> OLD.amount_asset_key OR NEW.amount <> OLD.amount
       OR NEW.reason <> OLD.reason OR NEW.provider_refund_id <> OLD.provider_refund_id OR NEW.created_at <> OLD.created_at THEN
        RAISE EXCEPTION 'what a refund is never changes' USING ERRCODE = 'RF002';
    END IF;

    IF (SELECT is_terminal FROM gateway.merchant_refund_status WHERE status = OLD.status) THEN
        RAISE EXCEPTION 'refund % is over (%) and stays as it is', OLD.refund_id, OLD.status USING ERRCODE = 'RF002';
    END IF;

    IF NEW.row_version <> OLD.row_version + 1 THEN
        RAISE EXCEPTION 'refund % changed without raising its version by one', OLD.refund_id USING ERRCODE = 'RF002';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER merchant_refund_guard
    BEFORE UPDATE ON gateway.merchant_refund
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_merchant_refund();

-- Refunds and their history are evidence: never deleted, and events never changed.
CREATE TRIGGER merchant_refund_no_delete BEFORE DELETE ON gateway.merchant_refund
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER merchant_refund_no_truncate BEFORE TRUNCATE ON gateway.merchant_refund
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER merchant_refund_event_append_only BEFORE UPDATE OR DELETE ON gateway.merchant_refund_event
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER merchant_refund_event_no_truncate BEFORE TRUNCATE ON gateway.merchant_refund_event
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();

INSERT INTO ops.schema_migration (version) VALUES ('024_merchant_refunds');

COMMIT;
