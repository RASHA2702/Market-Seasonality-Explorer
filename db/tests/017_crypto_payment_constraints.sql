-- Constraint tests for 017_crypto_payments. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/017_crypto_payment_constraints.sql

BEGIN;
SET CONSTRAINTS ALL IMMEDIATE;

INSERT INTO gateway.asset (asset_key, kind, code, network, scale, network_fee_asset_key, name) VALUES
    ('INR', 'FIAT', 'INR', NULL, 2, NULL, 'Indian Rupee'),
    ('USD', 'FIAT', 'USD', NULL, 2, NULL, 'US Dollar'),
    ('ETH@ethereum', 'CRYPTO', 'ETH', 'ethereum', 18, 'ETH@ethereum', 'Ether'),
    ('USDC@ethereum', 'CRYPTO', 'USDC', 'ethereum', 6, 'ETH@ethereum', 'USD Coin on Ethereum')
ON CONFLICT (asset_key) DO NOTHING;
INSERT INTO gateway.api_client (client_id, display_name, key_sha256) VALUES ('client-a', 'Test client', repeat('a', 64))
ON CONFLICT (client_id) DO NOTHING;

-- A payment of 10,000 rupees: 118 USDC = 1.77 fee + 0.3186 GST + 1.5 network fee + 114.4114 to the merchant.
CREATE FUNCTION pg_temp.new_payment(
    payment_id UUID,
    status TEXT DEFAULT 'AWAITING_DEPOSIT',
    pay_amount NUMERIC DEFAULT 118,
    gst NUMERIC DEFAULT 0.3186,
    settlement_kind TEXT DEFAULT 'STABLECOIN',
    pay_by TIMESTAMPTZ DEFAULT '2026-12-01T10:30:00Z',
    deposit_provider TEXT DEFAULT NULL,
    deposit_address TEXT DEFAULT NULL,
    deposit JSONB DEFAULT NULL,
    deposit_hash TEXT DEFAULT NULL,
    settlement JSONB DEFAULT NULL,
    settlement_hash TEXT DEFAULT NULL) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.crypto_payment (
        payment_id, client_id, customer_id, merchant_address, status,
        price_asset_key, price_amount, pay_asset_key, pay_amount, market_rate,
        settlement_kind, service_fee, gst_amount, network_fee, settlement_amount, pivot_amount, pivot_asset_key,
        price_path, pricing_policy_version, quote_created_at, pay_by,
        deposit_provider, deposit_address, deposit, deposit_transaction_hash,
        settlement_transfer, settlement_transaction_hash, created_at, updated_at)
    VALUES (
        payment_id, 'client-a', 'cust_verified', '0x1111111111111111111111111111111111111111', status,
        'INR', 10000, 'USDC@ethereum', pay_amount, 0.0118,
        settlement_kind, 1.77, gst, 1.5, 114.4114, 118, 'USD',
        '[]', 'test', '2026-12-01T10:00:00Z', pay_by,
        deposit_provider, deposit_address, deposit, deposit_hash,
        settlement, settlement_hash, '2026-12-01T10:00:00Z', '2026-12-01T10:00:00Z')
$$;

SELECT pg_temp.new_payment('a1700000-0000-0000-0000-000000000001');

DO $$
BEGIN
    -- The figures must add up: what the customer sends is the fee, the GST, the network fee and what the merchant gets.
    BEGIN
        PERFORM pg_temp.new_payment('a1700000-0000-0000-0000-000000000002', pay_amount => 118.000001);
        RAISE EXCEPTION 'FAILED: figures that do not add up were accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: what the customer sends must equal the fee, the GST, the network fee and the merchant''s amount';
    END;

    BEGIN
        PERFORM pg_temp.new_payment('a1700000-0000-0000-0000-000000000003', gst => -0.3186, pay_amount => 117.3628);
        RAISE EXCEPTION 'FAILED: a negative GST figure was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: GST is never negative';
    END;

    BEGIN
        PERFORM pg_temp.new_payment('a1700000-0000-0000-0000-000000000004', settlement_kind => 'RUPEES');
        RAISE EXCEPTION 'FAILED: a payment paid in rupees was stored with the stablecoin''s figures';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payment paid in rupees needs its own figures (migration 020 has the rest)';
    END;

    BEGIN
        PERFORM pg_temp.new_payment('a1700000-0000-0000-0000-000000000005', pay_by => '2026-12-01T10:00:00Z');
        RAISE EXCEPTION 'FAILED: a payment that must be paid by the moment it was quoted was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: the time to pay ends after the quote was made';
    END;

    BEGIN
        PERFORM pg_temp.new_payment('a1700000-0000-0000-0000-000000000006', status => 'PAID');
        RAISE EXCEPTION 'FAILED: a status that does not exist was accepted';
    EXCEPTION WHEN foreign_key_violation THEN
        RAISE NOTICE 'ok: a payment has one of the known statuses';
    END;

    -- A deposit and its transaction hash come together.
    BEGIN
        PERFORM pg_temp.new_payment('a1700000-0000-0000-0000-000000000007', deposit => '{"x":1}'::jsonb);
        RAISE EXCEPTION 'FAILED: a deposit without its transaction hash was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a deposit comes with its transaction hash';
    END;

    BEGIN
        PERFORM pg_temp.new_payment('a1700000-0000-0000-0000-000000000008', deposit_hash => '0xabc');
        RAISE EXCEPTION 'FAILED: a transaction hash without its deposit was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a transaction hash comes with its deposit';
    END;

    -- A settlement transfer and its transaction hash come together too.
    BEGIN
        PERFORM pg_temp.new_payment('a1700000-0000-0000-0000-000000000014', settlement => '{"x":1}'::jsonb);
        RAISE EXCEPTION 'FAILED: a settlement without its transaction hash was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a settlement comes with its transaction hash';
    END;

    BEGIN
        PERFORM pg_temp.new_payment('a1700000-0000-0000-0000-000000000015', settlement_hash => '0xabc');
        RAISE EXCEPTION 'FAILED: a settlement hash without its transfer was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a settlement hash comes with its transfer';
    END;

    -- A deposit address and the partner that allocated it come together, and belong to one payment.
    BEGIN
        PERFORM pg_temp.new_payment('a1700000-0000-0000-0000-000000000009', deposit_address => '0xaddress');
        RAISE EXCEPTION 'FAILED: an address without its provider was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a deposit address comes with its provider';
    END;

    PERFORM pg_temp.new_payment('a1700000-0000-0000-0000-000000000010', deposit_provider => 'custody', deposit_address => '0xaddress');
    BEGIN
        PERFORM pg_temp.new_payment('a1700000-0000-0000-0000-000000000011', deposit_provider => 'custody', deposit_address => '0xaddress');
        RAISE EXCEPTION 'FAILED: two payments shared a deposit address';
    EXCEPTION WHEN unique_violation THEN
        RAISE NOTICE 'ok: a deposit address belongs to one payment';
    END;

    -- A transaction pays one payment only.
    PERFORM pg_temp.new_payment(
        'a1700000-0000-0000-0000-000000000012', status => 'CONFIRMING', deposit => '{"x":1}'::jsonb, deposit_hash => '0xsame');
    BEGIN
        PERFORM pg_temp.new_payment(
            'a1700000-0000-0000-0000-000000000013', status => 'CONFIRMING', deposit => '{"x":1}'::jsonb, deposit_hash => '0xsame');
        RAISE EXCEPTION 'FAILED: one transaction paid two payments';
    EXCEPTION WHEN unique_violation THEN
        RAISE NOTICE 'ok: a transaction pays one payment only';
    END;
END $$;

-- History -----------------------------------------------------------------------------------------------------------
INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason) VALUES
    ('a1700000-0000-0000-0000-000000000001', 1, NULL, 'AWAITING_DEPOSIT', '2026-12-01T10:00:00Z', 'PAYMENT_CREATED'),
    ('a1700000-0000-0000-0000-000000000001', 2, 'AWAITING_DEPOSIT', 'CONFIRMING', '2026-12-01T10:05:00Z', 'DEPOSIT_SEEN'),
    ('a1700000-0000-0000-0000-000000000001', 3, 'CONFIRMING', 'RECEIVED', '2026-12-01T10:06:00Z', 'DEPOSIT_CONFIRMED');

DO $$
BEGIN
    BEGIN
        INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES ('a1700000-0000-0000-0000-000000000001', 4, 'RECEIVED', 'COMPLETED', now(), 'SKIP_AHEAD');
        RAISE EXCEPTION 'FAILED: a payment skipped straight to COMPLETED';
    EXCEPTION WHEN foreign_key_violation THEN
        RAISE NOTICE 'ok: payments can only follow allowed transitions';
    END;

    BEGIN
        INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES ('a1700000-0000-0000-0000-000000000001', 4, 'COMPLIANCE_REVIEW', 'READY_TO_SETTLE', now(), 'WRONG_PREVIOUS');
        RAISE EXCEPTION 'FAILED: an event that does not follow the previous one was accepted';
    EXCEPTION WHEN SQLSTATE 'OR002' THEN
        RAISE NOTICE 'ok: each event must continue from the previous state';
    END;

    BEGIN
        INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES ('a1700000-0000-0000-0000-000000000001', 5, 'RECEIVED', 'READY_TO_SETTLE', now(), 'GAP');
        RAISE EXCEPTION 'FAILED: an event that left a gap in the sequence was accepted';
    EXCEPTION WHEN SQLSTATE 'OR002' THEN
        RAISE NOTICE 'ok: events are numbered without gaps';
    END;

    BEGIN
        INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES ('a1700000-0000-0000-0000-000000000010', 1, NULL, 'CONFIRMING', now(), 'WRONG_START');
        RAISE EXCEPTION 'FAILED: a payment that began anywhere but awaiting its deposit was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: every payment begins awaiting its deposit';
    END;

    BEGIN
        INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES ('a1700000-0000-0000-0000-000000000001', 4, NULL, 'RECEIVED', now(), 'LATER_WITH_NO_PREVIOUS');
        RAISE EXCEPTION 'FAILED: a later event with no previous state was accepted';
    EXCEPTION WHEN check_violation OR SQLSTATE 'OR002' THEN
        RAISE NOTICE 'ok: only the first event has no previous state (no gap can hide behind a missing one)';
    END;

    BEGIN
        INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES ('a1700000-0000-0000-0000-000000000010', 1, 'AWAITING_DEPOSIT', 'AWAITING_DEPOSIT', now(), 'FIRST_WITH_PREVIOUS');
        RAISE EXCEPTION 'FAILED: a first event with a previous state was accepted';
    EXCEPTION WHEN check_violation OR foreign_key_violation THEN
        RAISE NOTICE 'ok: only the first event has no previous state';
    END;

    BEGIN
        UPDATE gateway.crypto_payment_event SET reason = 'REWRITTEN' WHERE payment_id = 'a1700000-0000-0000-0000-000000000001';
        RAISE EXCEPTION 'FAILED: a payment''s history was rewritten';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        RAISE NOTICE 'ok: history cannot be changed';
    END;

    BEGIN
        DELETE FROM gateway.crypto_payment_event;
        RAISE EXCEPTION 'FAILED: a payment''s history was deleted';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        RAISE NOTICE 'ok: history cannot be deleted';
    END;

    BEGIN
        TRUNCATE gateway.crypto_payment_event;
        RAISE EXCEPTION 'FAILED: the history was truncated';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        RAISE NOTICE 'ok: history cannot be truncated';
    END;
END $$;

-- An expired payment can take a late deposit, and a rejected one goes on to be frozen, released and refunded.
INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason) VALUES
    ('a1700000-0000-0000-0000-000000000010', 1, NULL, 'AWAITING_DEPOSIT', '2026-12-01T10:00:00Z', 'PAYMENT_CREATED'),
    ('a1700000-0000-0000-0000-000000000010', 2, 'AWAITING_DEPOSIT', 'EXPIRED', '2026-12-01T10:31:00Z', 'PAYMENT_WINDOW_ELAPSED'),
    ('a1700000-0000-0000-0000-000000000010', 3, 'EXPIRED', 'CONFIRMING', '2026-12-01T10:40:00Z', 'DEPOSIT_SEEN'),
    ('a1700000-0000-0000-0000-000000000010', 4, 'CONFIRMING', 'REFUND_PENDING', '2026-12-01T10:50:00Z', 'DEPOSIT_AFTER_DEADLINE'),
    ('a1700000-0000-0000-0000-000000000010', 5, 'REFUND_PENDING', 'REFUNDED', '2026-12-01T10:55:00Z', 'CRYPTO_REFUNDED');
INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason) VALUES
    ('a1700000-0000-0000-0000-000000000012', 1, NULL, 'AWAITING_DEPOSIT', '2026-12-01T10:00:00Z', 'PAYMENT_CREATED'),
    ('a1700000-0000-0000-0000-000000000012', 2, 'AWAITING_DEPOSIT', 'CONFIRMING', '2026-12-01T10:05:00Z', 'DEPOSIT_SEEN'),
    ('a1700000-0000-0000-0000-000000000012', 3, 'CONFIRMING', 'RECEIVED', '2026-12-01T10:06:00Z', 'DEPOSIT_CONFIRMED'),
    ('a1700000-0000-0000-0000-000000000012', 4, 'RECEIVED', 'COMPLIANCE_REJECTED', '2026-12-01T10:07:00Z', 'COMPLIANCE_REJECTED'),
    ('a1700000-0000-0000-0000-000000000012', 5, 'COMPLIANCE_REJECTED', 'FROZEN', '2026-12-01T10:08:00Z', 'FROZEN_AND_REPORTED'),
    ('a1700000-0000-0000-0000-000000000012', 6, 'FROZEN', 'REFUND_PENDING', '2026-12-01T10:09:00Z', 'RELEASED_FOR_REFUND');

DO $$
BEGIN
    BEGIN
        INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES ('a1700000-0000-0000-0000-000000000012', 7, 'REFUND_PENDING', 'COMPLETED', now(), 'WRONG_END');
        RAISE EXCEPTION 'FAILED: a payment waiting for its refund was completed';
    EXCEPTION WHEN foreign_key_violation THEN
        RAISE NOTICE 'ok: frozen crypto is refunded only after release, and a refund is not a completion';
    END;

    BEGIN
        INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES ('a1700000-0000-0000-0000-000000000010', 6, 'REFUNDED', 'CONFIRMING', now(), 'AFTER_THE_END');
        RAISE EXCEPTION 'FAILED: a finished payment moved again';
    EXCEPTION WHEN foreign_key_violation THEN
        RAISE NOTICE 'ok: a refunded payment is finished';
    END;
END $$;

-- Compliance decisions and reviewer actions --------------------------------------------------------------------------
INSERT INTO gateway.crypto_payment_compliance_decision (payment_id, sequence, outcome, reasons, screener, decided_at)
VALUES ('a1700000-0000-0000-0000-000000000012', 1, 'REJECTED', '["REVIEWER_REJECTED"]', 'reviewer:officer', '2026-12-01T10:07:00Z');

INSERT INTO gateway.crypto_payment_review_action (payment_id, sequence, action, reviewer, reason, report_reference, occurred_at)
VALUES ('a1700000-0000-0000-0000-000000000012', 1, 'FREEZE_AND_REPORT', 'officer', 'Matches a known scam address.', 'STR-2026-001', '2026-12-01T10:08:00Z');

DO $$
BEGIN
    BEGIN
        INSERT INTO gateway.crypto_payment_compliance_decision (payment_id, sequence, outcome, reasons, screener, decided_at)
        VALUES ('a1700000-0000-0000-0000-000000000012', 2, 'MAYBE', '[]', 'x', now());
        RAISE EXCEPTION 'FAILED: an unknown compliance outcome was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a compliance decision is approved, held or rejected';
    END;

    BEGIN
        INSERT INTO gateway.crypto_payment_compliance_decision (payment_id, sequence, outcome, reasons, screener, decided_at)
        VALUES ('a1700000-0000-0000-0000-000000000012', 1, 'APPROVED', '[]', 'x', now());
        RAISE EXCEPTION 'FAILED: a decision reused a sequence number';
    EXCEPTION WHEN unique_violation THEN
        RAISE NOTICE 'ok: each decision has its own place in the order';
    END;

    BEGIN
        INSERT INTO gateway.crypto_payment_compliance_decision (payment_id, sequence, outcome, reasons, screener, decided_at)
        VALUES ('a1700000-0000-0000-0000-0000000000ff', 1, 'APPROVED', '[]', 'x', now());
        RAISE EXCEPTION 'FAILED: a decision for a payment that does not exist was accepted';
    EXCEPTION WHEN foreign_key_violation THEN
        RAISE NOTICE 'ok: a decision belongs to a payment';
    END;

    BEGIN
        UPDATE gateway.crypto_payment_compliance_decision SET outcome = 'APPROVED';
        RAISE EXCEPTION 'FAILED: a compliance decision was changed';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        RAISE NOTICE 'ok: compliance decisions cannot be changed';
    END;

    BEGIN
        INSERT INTO gateway.crypto_payment_review_action (payment_id, sequence, action, reviewer, reason, report_reference, occurred_at)
        VALUES ('a1700000-0000-0000-0000-000000000012', 2, 'FREEZE_AND_REPORT', 'officer', 'No reference.', NULL, now());
        RAISE EXCEPTION 'FAILED: a freeze without the report''s reference was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: freezing needs the reference of the report filed';
    END;

    BEGIN
        INSERT INTO gateway.crypto_payment_review_action (payment_id, sequence, action, reviewer, reason, report_reference, occurred_at)
        VALUES ('a1700000-0000-0000-0000-000000000012', 2, 'RELEASE_FOR_REFUND', 'officer', 'Stray reference.', 'STR-2', now());
        RAISE EXCEPTION 'FAILED: a report reference on another action was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: only a freeze carries a report reference';
    END;

    BEGIN
        INSERT INTO gateway.crypto_payment_review_action (payment_id, sequence, action, reviewer, reason, report_reference, occurred_at)
        VALUES ('a1700000-0000-0000-0000-000000000012', 2, 'RELEASE_FOR_REFUND', 'officer', '   ', NULL, now());
        RAISE EXCEPTION 'FAILED: a review action without a reason was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: every review action needs a reason';
    END;

    BEGIN
        INSERT INTO gateway.crypto_payment_review_action (payment_id, sequence, action, reviewer, reason, report_reference, occurred_at)
        VALUES ('a1700000-0000-0000-0000-000000000012', 2, 'RELEASE_FOR_REFUND', 'officer', repeat('x', 2001), NULL, now());
        RAISE EXCEPTION 'FAILED: a reason of 2,001 characters was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a reason is at most 2,000 characters';
    END;

    BEGIN
        INSERT INTO gateway.crypto_payment_review_action (payment_id, sequence, action, reviewer, reason, report_reference, occurred_at)
        VALUES ('a1700000-0000-0000-0000-000000000012', 2, 'DELETE_EVERYTHING', 'officer', 'No.', NULL, now());
        RAISE EXCEPTION 'FAILED: an unknown review action was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a review action is one of the four';
    END;

    BEGIN
        DELETE FROM gateway.crypto_payment_review_action;
        RAISE EXCEPTION 'FAILED: a review action was deleted';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        RAISE NOTICE 'ok: reviewer actions cannot be deleted';
    END;
END $$;

-- The ledger: an entry belongs to an order or to a crypto payment, and to nothing else ---------------------------------
WITH entry AS (
    INSERT INTO ledger.journal_entry (entry_id, kind, order_id, posted_at)
    VALUES ('a1700000-0000-0000-0000-0000000000e1', 'CRYPTO_RECEIVED', 'a1700000-0000-0000-0000-000000000012', now())
    RETURNING entry_id
)
INSERT INTO ledger.journal_line (entry_id, line_number, account_code, asset_key, side, amount)
SELECT entry_id, line_number, account_code, asset_key, side, amount
  FROM entry,
       (VALUES (1, 'assets:hot_wallet:custody', 'USDC@ethereum', 'DEBIT', 118::numeric),
               (2, 'liabilities:funds_held_for_customers', 'USDC@ethereum', 'CREDIT', 118)) AS lines (line_number, account_code, asset_key, side, amount);

DO $$
BEGIN
    BEGIN
        WITH entry AS (
            INSERT INTO ledger.journal_entry (entry_id, kind, order_id, posted_at)
            VALUES ('a1700000-0000-0000-0000-0000000000e2', 'CRYPTO_RECEIVED', 'a1700000-0000-0000-0000-0000000000ff', now())
            RETURNING entry_id
        )
        INSERT INTO ledger.journal_line (entry_id, line_number, account_code, asset_key, side, amount)
        SELECT entry_id, line_number, account_code, asset_key, side, amount
          FROM entry,
               (VALUES (1, 'assets:hot_wallet:custody', 'USDC@ethereum', 'DEBIT', 5::numeric),
                       (2, 'liabilities:funds_held_for_customers', 'USDC@ethereum', 'CREDIT', 5)) AS lines (line_number, account_code, asset_key, side, amount);
        RAISE EXCEPTION 'FAILED: a journal entry for something that is neither an order nor a payment was accepted';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: a journal entry belongs to an order or to a crypto payment';
    END;

    -- An entry that belongs to no payment at all (a manual one) is still allowed.
    WITH entry AS (
        INSERT INTO ledger.journal_entry (entry_id, kind, order_id, posted_at)
        VALUES ('a1700000-0000-0000-0000-0000000000e3', 'OWNER_FUNDING', NULL, now())
        RETURNING entry_id
    )
    INSERT INTO ledger.journal_line (entry_id, line_number, account_code, asset_key, side, amount)
    SELECT entry_id, line_number, account_code, asset_key, side, amount
      FROM entry,
           (VALUES (1, 'assets:hot_wallet:custody', 'USDC@ethereum', 'DEBIT', 5::numeric),
                   (2, 'equity:owner_funding', 'USDC@ethereum', 'CREDIT', 5)) AS lines (line_number, account_code, asset_key, side, amount);
    RAISE NOTICE 'ok: an entry with no subject is still allowed';
END $$;

ROLLBACK;
