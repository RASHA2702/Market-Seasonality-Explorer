-- Constraint tests for 018_rupee_payment_states. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/018_rupee_payment_state_constraints.sql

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

-- A payment settled in stablecoin (rupee settlement is not stored yet); it is enough to hang history on.
INSERT INTO gateway.crypto_payment (
    payment_id, client_id, customer_id, merchant_address, status,
    price_asset_key, price_amount, pay_asset_key, pay_amount, market_rate,
    settlement_kind, service_fee, gst_amount, network_fee, settlement_amount, pivot_amount, pivot_asset_key,
    price_path, pricing_policy_version, quote_created_at, pay_by, created_at, updated_at)
VALUES (
    'a1800000-0000-0000-0000-000000000001', 'client-a', 'cust_verified', '0x1111111111111111111111111111111111111111', 'AWAITING_DEPOSIT',
    'INR', 10000, 'USDC@ethereum', 118, 0.0118,
    'STABLECOIN', 1.77, 0.3186, 1.5, 114.4114, 118, 'USD',
    '[]', 'test', '2026-12-01T10:00:00Z', '2026-12-01T10:30:00Z', '2026-12-01T10:00:00Z', '2026-12-01T10:00:00Z');

-- The journey of a merchant paid in rupees: sold, paid out, failed once, paid out again, confirmed.
INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason) VALUES
    ('a1800000-0000-0000-0000-000000000001', 1, NULL, 'AWAITING_DEPOSIT', '2026-12-01T10:00:00Z', 'PAYMENT_CREATED'),
    ('a1800000-0000-0000-0000-000000000001', 2, 'AWAITING_DEPOSIT', 'CONFIRMING', '2026-12-01T10:05:00Z', 'DEPOSIT_SEEN'),
    ('a1800000-0000-0000-0000-000000000001', 3, 'CONFIRMING', 'RECEIVED', '2026-12-01T10:06:00Z', 'DEPOSIT_CONFIRMED'),
    ('a1800000-0000-0000-0000-000000000001', 4, 'RECEIVED', 'READY_TO_SETTLE', '2026-12-01T10:07:00Z', 'COMPLIANCE_APPROVED'),
    ('a1800000-0000-0000-0000-000000000001', 5, 'READY_TO_SETTLE', 'SOLD', '2026-12-01T10:08:00Z', 'CRYPTO_SOLD'),
    ('a1800000-0000-0000-0000-000000000001', 6, 'SOLD', 'PAYOUT_INITIATED', '2026-12-01T10:09:00Z', 'PAYOUT_INITIATED'),
    ('a1800000-0000-0000-0000-000000000001', 7, 'PAYOUT_INITIATED', 'PAYOUT_FAILED', '2026-12-01T10:10:00Z', 'PAYOUT_NETWORK_UNAVAILABLE'),
    ('a1800000-0000-0000-0000-000000000001', 8, 'PAYOUT_FAILED', 'PAYOUT_INITIATED', '2026-12-01T10:20:00Z', 'PAYOUT_RETRIED'),
    ('a1800000-0000-0000-0000-000000000001', 9, 'PAYOUT_INITIATED', 'COMPLETED', '2026-12-01T10:25:00Z', 'PAYOUT_COMPLETED');
DO $$ BEGIN RAISE NOTICE 'ok: a payment is sold, paid out, retried after a failed payout, and completed'; END $$;

-- The same states, each used where it should and nowhere else. Every move below is tried from a payment whose history really
-- ends in the state it leaves, so it is the transition table that refuses it and nothing else.
CREATE FUNCTION pg_temp.payment_at(payment_id UUID, VARIADIC path TEXT[]) RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    step INTEGER;
    sends BOOLEAN := 'SETTLEMENT_SENT' = ANY (path);
BEGIN
    -- A stablecoin is sent only once its merchant falls due to be paid (migration 028), so a path that sends it has fixed that time: the very
    -- moment it is sent, which is after the approval. A path that does not send it has none (array_position is then null). The time is checked
    -- against the history, so that check waits until the whole path is written, and the file's own timing is put back after it. It is
    -- also sent only once what the merchant owes is decided, and for what is left (migration 030): here nothing was owed, so the
    -- decision took nothing and the transfer is the whole settlement. Only a payment ready to settle can have that decision written.
    SET CONSTRAINTS ALL DEFERRED;
    INSERT INTO gateway.crypto_payment (
        payment_id, client_id, customer_id, merchant_address, status,
        price_asset_key, price_amount, pay_asset_key, pay_amount, market_rate,
        settlement_kind, service_fee, gst_amount, network_fee, settlement_amount, pivot_amount, pivot_asset_key,
        price_path, pricing_policy_version, quote_created_at, pay_by, created_at, updated_at, settlement_due_at)
    VALUES (
        payment_id, 'client-a', 'cust_verified', '0x1111111111111111111111111111111111111111',
        CASE WHEN sends THEN 'READY_TO_SETTLE' ELSE 'AWAITING_DEPOSIT' END,
        'INR', 10000, 'USDC@ethereum', 118, 0.0118,
        'STABLECOIN', 1.77, 0.3186, 1.5, 114.4114, 118, 'USD',
        '[]', 'test', '2026-12-01T10:00:00Z', '2026-12-01T10:30:00Z', '2026-12-01T10:00:00Z', '2026-12-01T10:00:00Z',
        '2026-12-01T10:00:00Z'::timestamptz + array_position(path, 'SETTLEMENT_SENT') * interval '1 minute');

    IF sends THEN
        UPDATE gateway.crypto_payment p
           SET set_off = jsonb_build_object(
                   'repaid', jsonb_build_object('asset', 'INR', 'amount', '0.00'),
                   'taken', jsonb_build_object('asset', 'USDC@ethereum', 'amount', '0.000000'),
                   'rate', '0.0118',
                   'decidedAt', '2026-12-01T10:00:00Z'),
               settlement_transfer = jsonb_build_object('amount', jsonb_build_object('asset', 'USDC@ethereum', 'amount', '114.4114')),
               settlement_transaction_hash = '0x' || replace(payment_at.payment_id::text, '-', '')
         WHERE p.payment_id = payment_at.payment_id;
    END IF;

    FOR step IN 1 .. array_length(path, 1) LOOP
        INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (payment_id, step, CASE WHEN step = 1 THEN NULL ELSE path[step - 1] END, path[step],
                '2026-12-01T10:00:00Z'::timestamptz + step * interval '1 minute', 'TEST');
    END LOOP;
    SET CONSTRAINTS ALL IMMEDIATE;
END $$;

CREATE FUNCTION pg_temp.refused(payment_id UUID, sequence INTEGER, from_status TEXT, to_status TEXT) RETURNS BOOLEAN LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (payment_id, sequence, from_status, to_status, '2026-12-01T11:00:00Z', 'TEST');
    RETURN FALSE;
EXCEPTION WHEN foreign_key_violation THEN
    RETURN TRUE;
END $$;

-- A payment can be given up on after the sale, or after a payout failed (a person decides, when nothing is on its way).
SELECT pg_temp.payment_at('a1800000-0000-0000-0000-000000000003',
    'AWAITING_DEPOSIT', 'CONFIRMING', 'RECEIVED', 'READY_TO_SETTLE', 'SOLD', 'FAILED');
SELECT pg_temp.payment_at('a1800000-0000-0000-0000-000000000004',
    'AWAITING_DEPOSIT', 'CONFIRMING', 'RECEIVED', 'READY_TO_SETTLE', 'SOLD', 'PAYOUT_INITIATED', 'PAYOUT_FAILED', 'FAILED');
DO $$ BEGIN RAISE NOTICE 'ok: a payment can be given up on after the sale, or after a failed payout'; END $$;

DO $$
DECLARE
    -- each row: the history so far, then the move that must be refused
    forbidden TEXT[][] := ARRAY[
        ['AWAITING_DEPOSIT,CONFIRMING,RECEIVED,READY_TO_SETTLE',             'PAYOUT_INITIATED'],     -- a payout needs a sale first
        ['AWAITING_DEPOSIT,CONFIRMING,RECEIVED,READY_TO_SETTLE',             'PAYOUT_FAILED'],
        ['AWAITING_DEPOSIT,CONFIRMING,RECEIVED,READY_TO_SETTLE,SOLD',        'COMPLETED'],            -- nothing is complete until the network confirms
        ['AWAITING_DEPOSIT,CONFIRMING,RECEIVED,READY_TO_SETTLE,SOLD',        'PAYOUT_FAILED'],        -- a payout cannot fail before it started
        ['AWAITING_DEPOSIT,CONFIRMING,RECEIVED,READY_TO_SETTLE,SOLD,PAYOUT_INITIATED', 'FAILED'],     -- not given up on while the money may be on its way
        ['AWAITING_DEPOSIT,CONFIRMING,RECEIVED,READY_TO_SETTLE,SOLD,PAYOUT_INITIATED', 'SOLD'],
        ['AWAITING_DEPOSIT,CONFIRMING,RECEIVED,READY_TO_SETTLE,SOLD,PAYOUT_INITIATED,PAYOUT_FAILED', 'COMPLETED'],   -- tried again, not assumed done
        ['AWAITING_DEPOSIT,CONFIRMING,RECEIVED,READY_TO_SETTLE,SOLD,PAYOUT_INITIATED,COMPLETED', 'PAYOUT_INITIATED'],   -- a finished payment does not move
        ['AWAITING_DEPOSIT,CONFIRMING,RECEIVED,READY_TO_SETTLE,SOLD,FAILED', 'PAYOUT_INITIATED'],
        ['AWAITING_DEPOSIT,CONFIRMING,RECEIVED',                             'SOLD'],                 -- selling follows the approval
        ['AWAITING_DEPOSIT,CONFIRMING,RECEIVED,READY_TO_SETTLE,SETTLEMENT_SENT', 'SOLD']];           -- a stablecoin settlement is not sold on afterwards
    path TEXT[];
    next_status TEXT;
    id UUID;
    n INTEGER;
BEGIN
    FOR n IN 1 .. array_length(forbidden, 1) LOOP
        path := string_to_array(forbidden[n][1], ',');
        next_status := forbidden[n][2];
        id := ('a1800000-0000-0000-0000-' || lpad((100 + n)::text, 12, '0'))::uuid;
        PERFORM pg_temp.payment_at(id, VARIADIC path);
        IF NOT pg_temp.refused(id, array_length(path, 1) + 1, path[array_length(path, 1)], next_status) THEN
            RAISE EXCEPTION 'FAILED: % -> % was accepted', path[array_length(path, 1)], next_status;
        END IF;
    END LOOP;
    RAISE NOTICE 'ok: the rupee states are reached only in their order, and only given up on when nothing is on its way';
END $$;

DO $$
BEGIN
    IF (SELECT count(*) FROM gateway.crypto_payment_status WHERE status IN ('SOLD', 'PAYOUT_INITIATED', 'PAYOUT_FAILED') AND is_terminal) <> 0 THEN
        RAISE EXCEPTION 'FAILED: a state that goes on to another was marked as the end';
    END IF;
    RAISE NOTICE 'ok: no rupee state is final';
END $$;

ROLLBACK;
