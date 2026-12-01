-- Payments the customer makes in crypto (milestone M8): the payment with its quote, a state machine the database enforces,
-- its history, the compliance decisions and reviewer actions kept apart from the orders', and the ledger's link to either
-- kind of payment. One transaction; records itself in ops.schema_migration.
--
-- Status values are the C# CryptoPaymentStatus names in UPPER_SNAKE_CASE. A test compares the transition table below with
-- CryptoPaymentOrder's, so the two cannot drift apart silently.

BEGIN;

CREATE TABLE gateway.crypto_payment_status (
    status TEXT PRIMARY KEY,
    is_terminal BOOLEAN NOT NULL
);

INSERT INTO gateway.crypto_payment_status (status, is_terminal) VALUES
    ('AWAITING_DEPOSIT', FALSE),
    ('CONFIRMING', FALSE),
    ('RECEIVED', FALSE),
    ('COMPLIANCE_REVIEW', FALSE),
    ('READY_TO_SETTLE', FALSE),
    ('SETTLEMENT_SENT', FALSE),
    ('COMPLETED', TRUE),
    ('EXPIRED', FALSE),
    ('COMPLIANCE_REJECTED', FALSE),
    ('FROZEN', FALSE),
    ('REFUND_PENDING', FALSE),
    ('REFUNDED', TRUE),
    ('FAILED', TRUE);

CREATE TABLE gateway.crypto_payment_transition (
    from_status TEXT NOT NULL REFERENCES gateway.crypto_payment_status (status),
    to_status TEXT NOT NULL REFERENCES gateway.crypto_payment_status (status),
    PRIMARY KEY (from_status, to_status)
);

INSERT INTO gateway.crypto_payment_transition (from_status, to_status) VALUES
    ('AWAITING_DEPOSIT', 'CONFIRMING'),
    ('AWAITING_DEPOSIT', 'EXPIRED'),
    ('CONFIRMING', 'RECEIVED'),
    ('CONFIRMING', 'REFUND_PENDING'),
    -- A deposit that turns up after the payment expired is still looked at: refunded unless it was seen in time.
    ('EXPIRED', 'CONFIRMING'),
    ('RECEIVED', 'READY_TO_SETTLE'),
    ('RECEIVED', 'COMPLIANCE_REVIEW'),
    ('RECEIVED', 'COMPLIANCE_REJECTED'),
    ('COMPLIANCE_REVIEW', 'READY_TO_SETTLE'),
    ('COMPLIANCE_REVIEW', 'COMPLIANCE_REJECTED'),
    ('READY_TO_SETTLE', 'SETTLEMENT_SENT'),
    ('READY_TO_SETTLE', 'FAILED'),
    ('SETTLEMENT_SENT', 'COMPLETED'),
    ('SETTLEMENT_SENT', 'FAILED'),
    -- Rejected crypto is frozen and reported first; it can only be released by a later, reasoned decision.
    ('COMPLIANCE_REJECTED', 'FROZEN'),
    ('FROZEN', 'REFUND_PENDING'),
    ('REFUND_PENDING', 'REFUNDED');

-- The payment and its quote. The quote is not a separate table: a payment in crypto is priced and created in one step.
CREATE TABLE gateway.crypto_payment (
    payment_id UUID PRIMARY KEY,
    client_id TEXT NOT NULL REFERENCES gateway.api_client (client_id),
    customer_id TEXT NOT NULL CHECK (length(customer_id) BETWEEN 1 AND 128),
    -- The merchant's settlement wallet the stablecoin is sent to.
    merchant_address TEXT NOT NULL,
    status TEXT NOT NULL REFERENCES gateway.crypto_payment_status (status),

    -- What the merchant asked for, and what the customer sends for it.
    price_asset_key TEXT NOT NULL REFERENCES gateway.asset (asset_key),
    price_amount NUMERIC(38, 18) NOT NULL CHECK (price_amount > 0),
    pay_asset_key TEXT NOT NULL REFERENCES gateway.asset (asset_key),
    pay_amount NUMERIC(38, 18) NOT NULL CHECK (pay_amount > 0),
    -- Unconstrained NUMERIC: a crypto-per-fiat rate can need more than 18 decimals.
    market_rate NUMERIC NOT NULL CHECK (market_rate > 0),

    -- How the merchant is paid: in the stablecoin the customer sent. The fee, the GST on it and the network fee are taken
    -- from what the customer sent, so the figures must add up exactly.
    settlement_kind TEXT NOT NULL CHECK (settlement_kind = 'STABLECOIN'),
    service_fee NUMERIC(38, 18) NOT NULL CHECK (service_fee >= 0),
    gst_amount NUMERIC(38, 18) NOT NULL CHECK (gst_amount >= 0),
    network_fee NUMERIC(38, 18) NOT NULL CHECK (network_fee >= 0),
    settlement_amount NUMERIC(38, 18) NOT NULL CHECK (settlement_amount > 0),
    pivot_amount NUMERIC(38, 18) NOT NULL CHECK (pivot_amount > 0),
    pivot_asset_key TEXT NOT NULL REFERENCES gateway.asset (asset_key),
    -- Every price used, with observed_at, available_at and source, for audit and replay.
    price_path JSONB NOT NULL,
    pricing_policy_version TEXT NOT NULL,
    quote_created_at TIMESTAMPTZ NOT NULL,
    -- The deposit must be first seen by this time for the locked amount to be honoured.
    pay_by TIMESTAMPTZ NOT NULL,

    -- The partner's deposit address, and what happened at it. Each provider record is kept as evidence; the money is in the ledger.
    deposit_provider TEXT,
    deposit_address TEXT,
    deposit JSONB,
    deposit_transaction_hash TEXT,
    settlement_transfer JSONB,
    settlement_transaction_hash TEXT,
    settlement_confirmations INTEGER NOT NULL DEFAULT 0 CHECK (settlement_confirmations >= 0),
    refund JSONB,

    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    -- Optimistic concurrency for deployments with more than one API instance.
    row_version INTEGER NOT NULL DEFAULT 0,

    CONSTRAINT ck_crypto_payment_adds_up CHECK (pay_amount = service_fee + gst_amount + network_fee + settlement_amount),
    CONSTRAINT ck_crypto_payment_window CHECK (pay_by > quote_created_at),
    CONSTRAINT ck_crypto_payment_deposit_complete CHECK (
        (deposit IS NULL) = (deposit_transaction_hash IS NULL)),
    CONSTRAINT ck_crypto_payment_settlement_complete CHECK (
        (settlement_transfer IS NULL) = (settlement_transaction_hash IS NULL)),
    CONSTRAINT ck_crypto_payment_address_complete CHECK (
        (deposit_address IS NULL) = (deposit_provider IS NULL)),
    -- A deposit address belongs to one payment, and a transaction pays one payment only, once.
    CONSTRAINT uq_crypto_payment_address UNIQUE (deposit_provider, deposit_address),
    CONSTRAINT uq_crypto_payment_deposit UNIQUE (deposit_transaction_hash),
    CONSTRAINT uq_crypto_payment_settlement UNIQUE (settlement_transaction_hash)
);
CREATE INDEX ix_crypto_payment_client ON gateway.crypto_payment (client_id, created_at DESC);
CREATE INDEX ix_crypto_payment_customer_recent ON gateway.crypto_payment (client_id, customer_id, created_at DESC);
-- What the sweep looks at: payments waiting on the gateway or the network, and expired ones (a deposit can still turn up).
CREATE INDEX ix_crypto_payment_actionable ON gateway.crypto_payment (status, updated_at)
    WHERE status IN ('AWAITING_DEPOSIT', 'CONFIRMING', 'RECEIVED', 'READY_TO_SETTLE', 'SETTLEMENT_SENT', 'REFUND_PENDING', 'EXPIRED');
CREATE INDEX ix_crypto_payment_held ON gateway.crypto_payment (status, updated_at)
    WHERE status IN ('COMPLIANCE_REVIEW', 'COMPLIANCE_REJECTED', 'FROZEN');

-- History: append-only, and every event must follow an allowed edge from the previous one.
CREATE TABLE gateway.crypto_payment_event (
    payment_id UUID NOT NULL REFERENCES gateway.crypto_payment (payment_id),
    sequence INTEGER NOT NULL CHECK (sequence >= 1),
    from_status TEXT,
    to_status TEXT NOT NULL REFERENCES gateway.crypto_payment_status (status),
    occurred_at TIMESTAMPTZ NOT NULL,
    reason TEXT NOT NULL,
    PRIMARY KEY (payment_id, sequence),
    CONSTRAINT ck_crypto_payment_event_first CHECK ((sequence = 1) = (from_status IS NULL)),
    CONSTRAINT ck_crypto_payment_event_creation CHECK (sequence <> 1 OR to_status = 'AWAITING_DEPOSIT'),
    CONSTRAINT fk_crypto_payment_event_transition FOREIGN KEY (from_status, to_status)
        REFERENCES gateway.crypto_payment_transition (from_status, to_status)
);

CREATE FUNCTION gateway.assert_crypto_payment_event_continues_history() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    previous RECORD;
BEGIN
    IF NEW.sequence = 1 THEN
        RETURN NEW;
    END IF;

    SELECT sequence, to_status INTO previous
      FROM gateway.crypto_payment_event
     WHERE payment_id = NEW.payment_id
     ORDER BY sequence DESC
     LIMIT 1;

    IF NOT FOUND OR previous.sequence <> NEW.sequence - 1 OR previous.to_status IS DISTINCT FROM NEW.from_status THEN
        RAISE EXCEPTION 'crypto payment % event % does not continue from the previous event', NEW.payment_id, NEW.sequence
            USING ERRCODE = 'OR002';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER crypto_payment_event_continues_history
    BEFORE INSERT ON gateway.crypto_payment_event
    FOR EACH ROW EXECUTE FUNCTION gateway.assert_crypto_payment_event_continues_history();

-- Compliance decisions on a payment. The screening before a payment exists runs first, so the reference is checked at commit.
CREATE TABLE gateway.crypto_payment_compliance_decision (
    payment_id UUID NOT NULL REFERENCES gateway.crypto_payment (payment_id) DEFERRABLE INITIALLY DEFERRED,
    sequence INTEGER NOT NULL CHECK (sequence >= 1),
    outcome TEXT NOT NULL CHECK (outcome IN ('APPROVED', 'MANUAL_REVIEW', 'REJECTED')),
    reasons JSONB NOT NULL,
    screener TEXT NOT NULL,
    decided_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (payment_id, sequence)
);

-- Every reviewer action: who, what, when and why. Append-only.
CREATE TABLE gateway.crypto_payment_review_action (
    payment_id UUID NOT NULL REFERENCES gateway.crypto_payment (payment_id),
    sequence INTEGER NOT NULL CHECK (sequence >= 1),
    action TEXT NOT NULL CHECK (action IN ('APPROVE', 'REJECT', 'FREEZE_AND_REPORT', 'RELEASE_FOR_REFUND')),
    reviewer TEXT NOT NULL,
    reason TEXT NOT NULL CHECK (length(btrim(reason)) BETWEEN 1 AND 2000),
    report_reference TEXT,
    occurred_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (payment_id, sequence),
    CONSTRAINT ck_crypto_review_report_reference CHECK ((action = 'FREEZE_AND_REPORT') = (report_reference IS NOT NULL))
);
CREATE INDEX ix_crypto_review_action_reviewer ON gateway.crypto_payment_review_action (reviewer, occurred_at DESC);

CREATE TRIGGER crypto_payment_event_append_only BEFORE UPDATE OR DELETE ON gateway.crypto_payment_event
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER crypto_payment_compliance_append_only BEFORE UPDATE OR DELETE ON gateway.crypto_payment_compliance_decision
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER crypto_payment_review_append_only BEFORE UPDATE OR DELETE ON gateway.crypto_payment_review_action
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER crypto_payment_event_no_truncate BEFORE TRUNCATE ON gateway.crypto_payment_event
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER crypto_payment_compliance_no_truncate BEFORE TRUNCATE ON gateway.crypto_payment_compliance_decision
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER crypto_payment_review_no_truncate BEFORE TRUNCATE ON gateway.crypto_payment_review_action
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();

-- The ledger's entries belong to an order or to a crypto payment (the column keeps its name: it is the entry's subject).
-- A foreign key can name only one table, so it is replaced by a check at commit that the subject exists in either.
ALTER TABLE ledger.journal_entry DROP CONSTRAINT journal_entry_order_id_fkey;

CREATE FUNCTION ledger.assert_entry_subject_exists() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM gateway.payment_order WHERE order_id = NEW.order_id)
       AND NOT EXISTS (SELECT 1 FROM gateway.crypto_payment WHERE payment_id = NEW.order_id) THEN
        RAISE EXCEPTION 'journal entry % belongs to % which is neither an order nor a crypto payment', NEW.entry_id, NEW.order_id
            USING ERRCODE = 'LG004';
    END IF;

    RETURN NULL;
END $$;

CREATE CONSTRAINT TRIGGER journal_entry_subject_exists
    AFTER INSERT ON ledger.journal_entry
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW WHEN (NEW.order_id IS NOT NULL)
    EXECUTE FUNCTION ledger.assert_entry_subject_exists();

INSERT INTO ops.schema_migration (version) VALUES ('017_crypto_payments');

COMMIT;
