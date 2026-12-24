-- Netbanking and bank transfer (milestone M5), second part: bank transfer. A payment attempt may now be made by bank transfer: the
-- customer sends the money from their own bank to an account made for this one payment (its virtual account, kept as the attempt's
-- rail reference, one account to one attempt), and the payment waits for the money to arrive. Nothing is kept of the customer's
-- bank: no brand, no last digits. When the bank reports money it has received, the gateway keeps a record of it (a bank credit,
-- kept once however often the bank reports it, with an append-only history) and either matches it to the payment waiting for it
-- or holds it, in its own account of the books, until it is sent back. The database holds the rules that keep the money right,
-- whatever the code does: a credit pays only the bank transfer whose account it was sent to, for exactly the amount asked, while
-- that payment still waits, if it came in time and the order can still be paid; one credit pays a payment; a bank transfer is
-- approved only for money that was matched to it, and money that was matched is applied, never left to time out; and money
-- that pays nothing is booked as held and as returned in the ledger, whose entries may now belong to a credit as well as to an order or a
-- crypto payment. The attempts already stored are unchanged. One transaction; records itself in ops.schema_migration.

BEGIN;

ALTER TABLE gateway.payment_attempt
    DROP CONSTRAINT payment_attempt_method_check,
    DROP CONSTRAINT payment_attempt_challenge_kind_check,
    ADD CONSTRAINT payment_attempt_method_check CHECK (method IN ('CARD', 'UPI', 'NETBANKING', 'BANK_TRANSFER')),
    ADD CONSTRAINT payment_attempt_challenge_kind_check CHECK (challenge_kind IN ('OTP', 'UPI_APPROVAL', 'BANK_APPROVAL', 'BANK_TRANSFER')),
    ADD CONSTRAINT ck_payment_attempt_bank_transfer_has_no_card_details CHECK (method <> 'BANK_TRANSFER' OR (instrument_brand IS NULL AND instrument_last4 IS NULL)),
    -- Only a bank transfer waits for a transfer, and a bank transfer waits for nothing else.
    ADD CONSTRAINT ck_payment_attempt_transfer_challenge_is_bank_transfer CHECK (challenge_kind IS NULL OR (challenge_kind = 'BANK_TRANSFER') = (method = 'BANK_TRANSFER')),
    -- A bank transfer's rail reference is the account the money is to be sent to: an account number.
    ADD CONSTRAINT ck_payment_attempt_bank_transfer_account CHECK (method <> 'BANK_TRANSFER' OR rail_reference IS NULL OR rail_reference ~ '^[0-9]{9,18}$');

-- An account is made for one payment attempt, and money is matched to its payment by it.
CREATE UNIQUE INDEX ux_payment_attempt_transfer_account ON gateway.payment_attempt (rail_reference)
    WHERE method = 'BANK_TRANSFER' AND rail_reference IS NOT NULL;

CREATE TABLE gateway.bank_credit_status (
    status TEXT PRIMARY KEY,
    is_terminal BOOLEAN NOT NULL
);

INSERT INTO gateway.bank_credit_status (status, is_terminal) VALUES
    ('RECEIVED', FALSE), ('MATCHED', FALSE), ('APPLIED', TRUE), ('TO_RETURN', FALSE), ('RETURNED', TRUE);

-- The steps a credit may take: decided once, then finished.
CREATE TABLE gateway.bank_credit_transition (
    from_status TEXT NOT NULL REFERENCES gateway.bank_credit_status (status),
    to_status TEXT NOT NULL REFERENCES gateway.bank_credit_status (status),
    PRIMARY KEY (from_status, to_status)
);

INSERT INTO gateway.bank_credit_transition (from_status, to_status) VALUES
    ('RECEIVED', 'MATCHED'), ('RECEIVED', 'TO_RETURN'), ('MATCHED', 'APPLIED'), ('TO_RETURN', 'RETURNED');

CREATE TABLE gateway.bank_credit (
    credit_id UUID PRIMARY KEY,
    -- The bank's own identifier for the credit, which the ledger and the daily report use. A credit the bank reports twice is one credit.
    bank_credit_id TEXT NOT NULL UNIQUE CHECK (bank_credit_id ~ '^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$'),
    -- The account the money was sent to: a bank transfer's account, when it is one of ours.
    account_number TEXT NOT NULL CHECK (account_number ~ '^[A-Za-z0-9]{4,32}$'),
    amount_asset_key TEXT NOT NULL REFERENCES gateway.asset (asset_key),
    amount NUMERIC(38, 18) NOT NULL CHECK (amount > 0),
    network TEXT NOT NULL CHECK (network IN ('IMPS', 'NEFT', 'RTGS')),
    -- The sender as the bank gives it, masked: never a full account number.
    sender_label TEXT CHECK (length(sender_label) BETWEEN 1 AND 64 AND sender_label !~ '[0-9]([ -]?[0-9]){12}'),
    -- When the money reached the gateway's account, by the bank's clock.
    received_at TIMESTAMPTZ NOT NULL,
    status TEXT NOT NULL REFERENCES gateway.bank_credit_status (status),
    -- The bank transfer the account belongs to, when the credit names one: set when it is matched, or when it is held for a payment of ours.
    attempt_id UUID REFERENCES gateway.payment_attempt (attempt_id),
    order_id UUID REFERENCES gateway.payment_order (order_id),
    client_id TEXT REFERENCES gateway.api_client (client_id),
    return_reason TEXT CHECK (return_reason IN ('UNKNOWN_REFERENCE', 'WRONG_AMOUNT', 'LATE_OR_CLOSED', 'ALREADY_PAID', 'ORDER_CLOSED')),
    return_reference TEXT UNIQUE CHECK (return_reference ~ '^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$'),
    returned_at TIMESTAMPTZ,
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    row_version INTEGER NOT NULL CHECK (row_version >= 1),
    CONSTRAINT ck_bank_credit_payment_is_whole CHECK ((attempt_id IS NULL) = (order_id IS NULL) AND (attempt_id IS NULL) = (client_id IS NULL)),
    CONSTRAINT ck_bank_credit_received_names_no_payment CHECK (status <> 'RECEIVED' OR attempt_id IS NULL),
    CONSTRAINT ck_bank_credit_paid_names_its_payment CHECK (status NOT IN ('MATCHED', 'APPLIED') OR attempt_id IS NOT NULL),
    -- Money that is held, or sent back, says why; money that pays a payment does not.
    CONSTRAINT ck_bank_credit_held_has_a_reason CHECK ((status IN ('TO_RETURN', 'RETURNED')) = (return_reason IS NOT NULL)),
    -- Only money sent to an account that is none of ours names no payment.
    CONSTRAINT ck_bank_credit_unknown_names_no_payment CHECK (return_reason IS NULL OR (return_reason = 'UNKNOWN_REFERENCE') = (attempt_id IS NULL)),
    CONSTRAINT ck_bank_credit_return_pair CHECK ((return_reference IS NULL) = (returned_at IS NULL)),
    CONSTRAINT ck_bank_credit_returned CHECK ((status = 'RETURNED') = (return_reference IS NOT NULL))
);

-- At most one credit pays a payment, from the moment it is matched.
CREATE UNIQUE INDEX ux_bank_credit_pays_one_payment ON gateway.bank_credit (attempt_id) WHERE status IN ('MATCHED', 'APPLIED');
-- What the processor's sweep still has to do: credits it has not decided, not finished, or not sent back.
CREATE INDEX ix_bank_credit_open ON gateway.bank_credit (status, received_at, credit_id) WHERE status IN ('RECEIVED', 'MATCHED', 'TO_RETURN');
CREATE INDEX ix_bank_credit_received_at ON gateway.bank_credit (received_at);
CREATE INDEX ix_bank_credit_returned_at ON gateway.bank_credit (returned_at) WHERE returned_at IS NOT NULL;

CREATE TABLE gateway.bank_credit_event (
    credit_id UUID NOT NULL REFERENCES gateway.bank_credit (credit_id),
    sequence INTEGER NOT NULL CHECK (sequence >= 1),
    from_status TEXT,
    to_status TEXT NOT NULL REFERENCES gateway.bank_credit_status (status),
    occurred_at TIMESTAMPTZ NOT NULL,
    reason TEXT NOT NULL CHECK (reason ~ '^[A-Z][A-Z0-9_]{1,63}$'),
    PRIMARY KEY (credit_id, sequence),
    -- A credit's history begins with its being received.
    CONSTRAINT ck_bank_credit_event_first CHECK ((sequence = 1) = (from_status IS NULL) AND (sequence <> 1 OR to_status = 'RECEIVED')),
    -- Each step gives the reason that belongs to it; for sending money back, it is why.
    CONSTRAINT ck_bank_credit_event_reason CHECK (
        CASE to_status
            WHEN 'RECEIVED' THEN reason = 'CREDIT_RECEIVED'
            WHEN 'MATCHED' THEN reason = 'MATCHED_TO_PAYMENT'
            WHEN 'APPLIED' THEN reason = 'APPLIED_TO_PAYMENT'
            WHEN 'TO_RETURN' THEN reason IN ('UNKNOWN_REFERENCE', 'WRONG_AMOUNT', 'LATE_OR_CLOSED', 'ALREADY_PAID', 'ORDER_CLOSED')
            WHEN 'RETURNED' THEN reason = 'RETURNED_TO_SENDER'
        END),
    CONSTRAINT fk_bank_credit_event_transition FOREIGN KEY (from_status, to_status)
        REFERENCES gateway.bank_credit_transition (from_status, to_status)
);

-- A new credit is one the bank has just reported: received, and at its first version.
CREATE FUNCTION gateway.guard_new_bank_credit() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.status <> 'RECEIVED' OR NEW.row_version <> 1 THEN
        RAISE EXCEPTION 'bank credit % is stored as it was reported: received, at version 1', NEW.credit_id USING ERRCODE = 'BC002';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER bank_credit_is_new
    BEFORE INSERT ON gateway.bank_credit
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_new_bank_credit();

-- Each event continues from the one before it.
CREATE FUNCTION gateway.assert_bank_credit_event_continues_history() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    previous RECORD;
BEGIN
    IF NEW.sequence = 1 THEN
        RETURN NEW;
    END IF;

    SELECT sequence, to_status INTO previous
      FROM gateway.bank_credit_event
     WHERE credit_id = NEW.credit_id
     ORDER BY sequence DESC
     LIMIT 1;

    IF NOT FOUND OR previous.sequence <> NEW.sequence - 1 OR previous.to_status <> NEW.from_status THEN
        RAISE EXCEPTION 'bank credit % event % does not continue from the previous event', NEW.credit_id, NEW.sequence
            USING ERRCODE = 'BC001';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER bank_credit_event_continues_history
    BEFORE INSERT ON gateway.bank_credit_event
    FOR EACH ROW EXECUTE FUNCTION gateway.assert_bank_credit_event_continues_history();

-- At commit, a credit is where its history ends, and the reason it is sent back is the reason of the step that held it. Run for the
-- credit when it is stored or changed and for its history when a step is recorded, so a step recorded without the credit
-- moving with it, or the reverse, is caught.
CREATE FUNCTION gateway.check_bank_credit_agrees_with_history(subject UUID) RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    stored RECORD;
    last_status TEXT;
    held_reason TEXT;
BEGIN
    SELECT status, return_reason INTO stored FROM gateway.bank_credit WHERE credit_id = subject;
    IF NOT FOUND THEN
        RETURN;
    END IF;

    SELECT to_status INTO last_status
      FROM gateway.bank_credit_event
     WHERE credit_id = subject
     ORDER BY sequence DESC
     LIMIT 1;

    IF last_status IS DISTINCT FROM stored.status THEN
        RAISE EXCEPTION 'bank credit % is % but its history ends at %', subject, stored.status, last_status USING ERRCODE = 'BC001';
    END IF;

    SELECT reason INTO held_reason FROM gateway.bank_credit_event WHERE credit_id = subject AND to_status = 'TO_RETURN';
    IF stored.return_reason IS DISTINCT FROM held_reason THEN
        RAISE EXCEPTION 'bank credit % is sent back for % but its history says %', subject, stored.return_reason, held_reason
            USING ERRCODE = 'BC001';
    END IF;
END $$;

CREATE FUNCTION gateway.assert_bank_credit_matches_history() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM gateway.check_bank_credit_agrees_with_history(NEW.credit_id);
    RETURN NULL;
END $$;

CREATE CONSTRAINT TRIGGER bank_credit_matches_history
    AFTER INSERT OR UPDATE ON gateway.bank_credit
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION gateway.assert_bank_credit_matches_history();

CREATE CONSTRAINT TRIGGER bank_credit_event_matches_history
    AFTER INSERT ON gateway.bank_credit_event
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION gateway.assert_bank_credit_matches_history();

-- What a credit is never changes, what it names or why it is held is set once, and each change raises the version by one.
CREATE FUNCTION gateway.guard_bank_credit() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.credit_id <> OLD.credit_id OR NEW.bank_credit_id <> OLD.bank_credit_id OR NEW.account_number <> OLD.account_number
       OR NEW.amount_asset_key <> OLD.amount_asset_key OR NEW.amount <> OLD.amount OR NEW.network <> OLD.network
       OR NEW.sender_label IS DISTINCT FROM OLD.sender_label OR NEW.received_at <> OLD.received_at OR NEW.created_at <> OLD.created_at THEN
        RAISE EXCEPTION 'what a bank credit is never changes' USING ERRCODE = 'BC002';
    END IF;

    IF (OLD.attempt_id IS NOT NULL AND NEW.attempt_id IS DISTINCT FROM OLD.attempt_id)
       OR (OLD.order_id IS NOT NULL AND NEW.order_id IS DISTINCT FROM OLD.order_id)
       OR (OLD.client_id IS NOT NULL AND NEW.client_id IS DISTINCT FROM OLD.client_id)
       OR (OLD.return_reason IS NOT NULL AND NEW.return_reason IS DISTINCT FROM OLD.return_reason)
       OR (OLD.return_reference IS NOT NULL AND NEW.return_reference IS DISTINCT FROM OLD.return_reference)
       OR (OLD.returned_at IS NOT NULL AND NEW.returned_at IS DISTINCT FROM OLD.returned_at) THEN
        RAISE EXCEPTION 'what a bank credit names, and why it is sent back, is set once' USING ERRCODE = 'BC002';
    END IF;

    IF NEW.row_version <> OLD.row_version + 1 THEN
        RAISE EXCEPTION 'bank credit % changed without raising its version by one', OLD.credit_id USING ERRCODE = 'BC002';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER bank_credit_guard
    BEFORE UPDATE ON gateway.bank_credit
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_bank_credit();

-- A credit that names a payment names the bank transfer whose account it was sent to, of the same order and merchant. One that pays it
-- pays it for exactly the amount asked, while it still waits, if it came in time and the order can still be paid; and one that is
-- applied was applied to a payment that was taken. The payment's row is locked first, so what is decided about it, here and in the
-- processor, is decided one at a time.
CREATE FUNCTION gateway.guard_bank_credit_payment() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    paying RECORD;
BEGIN
    SELECT order_id, client_id, method, rail_reference, amount_asset_key, amount, status, expires_at INTO paying
      FROM gateway.payment_attempt
     WHERE attempt_id = NEW.attempt_id
       FOR UPDATE;

    IF NOT FOUND OR paying.method <> 'BANK_TRANSFER' OR paying.rail_reference IS DISTINCT FROM NEW.account_number
       OR paying.order_id <> NEW.order_id OR paying.client_id <> NEW.client_id THEN
        RAISE EXCEPTION 'bank credit % names payment %, which is not the bank transfer of account %', NEW.credit_id, NEW.attempt_id, NEW.account_number
            USING ERRCODE = 'BC003';
    END IF;

    IF NEW.status = 'MATCHED' THEN
        IF paying.amount_asset_key <> NEW.amount_asset_key OR paying.amount <> NEW.amount THEN
            RAISE EXCEPTION 'bank credit % is for % % but payment % asks for exactly % %', NEW.credit_id, NEW.amount, NEW.amount_asset_key,
                NEW.attempt_id, paying.amount, paying.amount_asset_key
                USING ERRCODE = 'BC003';
        END IF;

        IF paying.status <> 'AWAITING_AUTHENTICATION' THEN
            RAISE EXCEPTION 'payment % is %: it is not waiting for money', NEW.attempt_id, paying.status USING ERRCODE = 'BC003';
        END IF;

        IF NEW.received_at >= paying.expires_at THEN
            RAISE EXCEPTION 'bank credit % came at or after payment % timed out', NEW.credit_id, NEW.attempt_id USING ERRCODE = 'BC003';
        END IF;

        IF NOT EXISTS (
            SELECT 1 FROM gateway.payment_order
             WHERE order_id = NEW.order_id AND status = 'AWAITING_FIAT_PAYMENT' AND payment_deadline > NEW.received_at) THEN
            RAISE EXCEPTION 'order % can no longer be paid by bank credit %', NEW.order_id, NEW.credit_id USING ERRCODE = 'BC003';
        END IF;
    ELSIF NEW.status = 'APPLIED' AND paying.status NOT IN ('CAPTURED', 'REFUNDED') THEN
        RAISE EXCEPTION 'bank credit % is applied to payment % which was not taken', NEW.credit_id, NEW.attempt_id USING ERRCODE = 'BC003';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER bank_credit_pays_its_payment
    BEFORE UPDATE ON gateway.bank_credit
    FOR EACH ROW WHEN (NEW.attempt_id IS NOT NULL AND NEW.status IN ('MATCHED', 'APPLIED', 'TO_RETURN') AND NEW.status IS DISTINCT FROM OLD.status)
    EXECUTE FUNCTION gateway.guard_bank_credit_payment();

-- A bank transfer is approved only for money that was matched to it.
CREATE FUNCTION gateway.guard_bank_transfer_approval() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM gateway.bank_credit WHERE attempt_id = NEW.attempt_id AND status = 'MATCHED') THEN
        RAISE EXCEPTION 'bank transfer payment % is approved only for money that was matched to it', NEW.attempt_id USING ERRCODE = 'BC004';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER payment_attempt_transfer_approved_by_money
    BEFORE UPDATE ON gateway.payment_attempt
    FOR EACH ROW WHEN (NEW.method = 'BANK_TRANSFER' AND NEW.status = 'AUTHORIZED' AND OLD.status IS DISTINCT FROM 'AUTHORIZED')
    EXECUTE FUNCTION gateway.guard_bank_transfer_approval();

-- Money that was matched to a payment is applied to it: the payment is not left to time out, be replaced or fail.
CREATE FUNCTION gateway.guard_matched_transfer_is_applied() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF EXISTS (SELECT 1 FROM gateway.bank_credit WHERE attempt_id = NEW.attempt_id AND status = 'MATCHED') THEN
        RAISE EXCEPTION 'bank transfer payment % has money matched to it and is not ended (%)', NEW.attempt_id, NEW.status USING ERRCODE = 'BC005';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER payment_attempt_matched_transfer_not_ended
    BEFORE UPDATE ON gateway.payment_attempt
    FOR EACH ROW WHEN (NEW.method = 'BANK_TRANSFER' AND OLD.status = 'AWAITING_AUTHENTICATION'
                       AND NEW.status NOT IN ('AWAITING_AUTHENTICATION', 'AUTHORIZED'))
    EXECUTE FUNCTION gateway.guard_matched_transfer_is_applied();

-- A ledger entry belongs to an order, a crypto payment, or now a bank credit (the money that pays nothing, held and sent back).
-- The entry's subject is checked at commit, in whichever of the three it is.
CREATE OR REPLACE FUNCTION ledger.assert_entry_subject_exists() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM gateway.payment_order WHERE order_id = NEW.order_id)
       AND NOT EXISTS (SELECT 1 FROM gateway.crypto_payment WHERE payment_id = NEW.order_id)
       AND NOT EXISTS (SELECT 1 FROM gateway.bank_credit WHERE credit_id = NEW.order_id) THEN
        RAISE EXCEPTION 'journal entry % belongs to % which is neither an order, a crypto payment nor a bank credit', NEW.entry_id, NEW.order_id
            USING ERRCODE = 'LG004';
    END IF;

    RETURN NULL;
END $$;

-- Credits and their history are evidence: never deleted, and events never changed.
CREATE TRIGGER bank_credit_no_delete BEFORE DELETE ON gateway.bank_credit
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER bank_credit_no_truncate BEFORE TRUNCATE ON gateway.bank_credit
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER bank_credit_event_append_only BEFORE UPDATE OR DELETE ON gateway.bank_credit_event
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER bank_credit_event_no_truncate BEFORE TRUNCATE ON gateway.bank_credit_event
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();

INSERT INTO ops.schema_migration (version) VALUES ('032_bank_transfer');

COMMIT;
