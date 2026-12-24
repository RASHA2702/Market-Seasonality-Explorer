-- Constraint tests for 031_netbanking. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/031_netbanking_constraints.sql

BEGIN;

INSERT INTO gateway.asset (asset_key, kind, code, network, scale, network_fee_asset_key, name) VALUES
    ('INR', 'FIAT', 'INR', NULL, 2, NULL, 'Indian Rupee'),
    ('USD', 'FIAT', 'USD', NULL, 2, NULL, 'US Dollar'),
    ('ETH@ethereum', 'CRYPTO', 'ETH', 'ethereum', 18, 'ETH@ethereum', 'Ether'),
    ('USDC@ethereum', 'CRYPTO', 'USDC', 'ethereum', 6, 'ETH@ethereum', 'USD Coin on Ethereum')
ON CONFLICT (asset_key) DO NOTHING;
INSERT INTO gateway.api_client (client_id, display_name, key_sha256) VALUES ('client-031', 'Test client', repeat('3', 64));
INSERT INTO gateway.quote (
    quote_id, client_id, source_asset_key, source_amount, service_fee, net_source_amount,
    destination_asset_key, gross_destination_amount, network_fee, destination_amount,
    market_rate, customer_rate, pivot_asset_key, pivot_amount, price_path, pricing_policy_version, created_at, expires_at)
VALUES ('70000000-0000-0000-0000-000000000031', 'client-031', 'INR', 10000, 150, 9850,
        'USDC@ethereum', 115.64885, 1.5, 114.14885, 0.0118, 0.011741, 'USD', 118, '[]', 'test',
        '2026-11-24T12:00:00Z', '2026-11-24T12:01:00Z');
INSERT INTO gateway.payment_order (
    order_id, client_id, customer_id, quote_id, destination_address, status, payment_deadline, created_at, updated_at)
VALUES ('80000000-0000-0000-0000-000000000031', 'client-031', 'cust_verified', '70000000-0000-0000-0000-000000000031',
        '0x1111111111111111111111111111111111111111', 'AWAITING_FIAT_PAYMENT', '2026-11-24T12:15:00Z',
        '2026-11-24T12:00:00Z', '2026-11-24T12:00:00Z');
INSERT INTO gateway.order_event (order_id, sequence, from_status, to_status, occurred_at, reason)
VALUES ('80000000-0000-0000-0000-000000000031', 1, NULL, 'AWAITING_FIAT_PAYMENT', '2026-11-24T12:00:00Z', 'ORDER_CREATED');

-- An attempt (number n) that has started and is waiting for the customer's approval: of the given method, bank or UPI address, and kind of approval.
CREATE FUNCTION pg_temp.waiting_attempt(n INT, method TEXT, label TEXT, challenge TEXT) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.payment_attempt (
        attempt_id, order_id, client_id, method, amount_asset_key, amount, status, instrument_label, rail_reference,
        challenge_kind, challenge_max_tries, challenge_tries_used, created_at, updated_at, expires_at, row_version)
    VALUES (('a0310000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid, '80000000-0000-0000-0000-000000000031', 'client-031', method,
            'INR', 10000, 'AWAITING_AUTHENTICATION', label, 'rail_' || n, challenge, 1, 0,
            '2026-11-24T12:01:00Z', '2026-11-24T12:01:00Z', '2026-11-24T12:11:00Z', 2);
    INSERT INTO gateway.payment_attempt_event (attempt_id, sequence, from_status, to_status, occurred_at, reason) VALUES
        (('a0310000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid, 1, NULL, 'STARTED', '2026-11-24T12:01:00Z', 'ATTEMPT_STARTED'),
        (('a0310000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid, 2, 'STARTED', 'AWAITING_AUTHENTICATION', '2026-11-24T12:01:00Z', 'AUTHENTICATION_REQUIRED');
$$;

-- Runs the statement and says which constraint refused it (a check violation), or NULL if nothing did. A refusal must be by the rule meant,
-- not just by some rule, so each case below names the constraint that has to be the one.
CREATE FUNCTION pg_temp.refused_by(statement TEXT) RETURNS TEXT LANGUAGE plpgsql AS $$
DECLARE
    violated TEXT;
BEGIN
    EXECUTE statement;
    RETURN NULL;
EXCEPTION WHEN check_violation THEN
    GET STACKED DIAGNOSTICS violated = CONSTRAINT_NAME;
    RETURN violated;
END $$;

SELECT pg_temp.waiting_attempt(1, 'NETBANKING', 'Sandbox Bank', 'BANK_APPROVAL');
SELECT pg_temp.waiting_attempt(2, 'UPI', 'success@sandbox', 'UPI_APPROVAL');

-- Fixtures are consistent, so checking the history at commit passes for them.
SET CONSTRAINTS gateway.payment_attempt_matches_history IMMEDIATE;
SET CONSTRAINTS gateway.payment_attempt_matches_history DEFERRED;

DO $$
DECLARE
    refused TEXT;
BEGIN
    IF (SELECT array_agg(method || ':' || challenge_kind ORDER BY attempt_id) FROM gateway.payment_attempt WHERE client_id = 'client-031')
       IS DISTINCT FROM ARRAY['NETBANKING:BANK_APPROVAL', 'UPI:UPI_APPROVAL'] THEN
        RAISE EXCEPTION 'FAILED: a netbanking payment waiting for its bank, and a UPI one waiting for its app, were not kept as given';
    END IF;
    RAISE NOTICE 'ok: a payment by netbanking may wait for the customer to approve it at their bank, next to the earlier methods';

    -- Only the methods and the kinds of approval the gateway has.
    refused := pg_temp.refused_by($q$SELECT pg_temp.waiting_attempt(3, 'WALLET', 'Sandbox Wallet', 'OTP')$q$);
    IF refused IS DISTINCT FROM 'payment_attempt_method_check' THEN
        RAISE EXCEPTION 'FAILED: a method that is not allowed was kept or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: a method must be one of the allowed ones';

    refused := pg_temp.refused_by($q$SELECT pg_temp.waiting_attempt(4, 'NETBANKING', 'Sandbox Bank', 'SMS_LINK')$q$);
    IF refused IS DISTINCT FROM 'payment_attempt_challenge_kind_check' THEN
        RAISE EXCEPTION 'FAILED: a kind of approval that is not allowed was kept or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: a kind of approval must be one of the allowed ones';

    -- Only a netbanking payment waits for a bank's approval.
    refused := pg_temp.refused_by($q$SELECT pg_temp.waiting_attempt(5, 'UPI', 'success@sandbox', 'BANK_APPROVAL')$q$);
    IF refused IS DISTINCT FROM 'ck_payment_attempt_bank_approval_is_netbanking' THEN
        RAISE EXCEPTION 'FAILED: a UPI payment was made to wait for a bank''s approval, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: only a netbanking payment waits for a bank''s approval';

    refused := pg_temp.refused_by($q$SELECT pg_temp.waiting_attempt(6, 'CARD', 'Visa ····1111', 'BANK_APPROVAL')$q$);
    IF refused IS DISTINCT FROM 'ck_payment_attempt_bank_approval_is_netbanking' THEN
        RAISE EXCEPTION 'FAILED: a card payment was made to wait for a bank''s approval, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: nor does a card payment';

    -- A netbanking payment is the name of a bank: no brand, no last digits, no issuing country.
    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.payment_attempt (
            attempt_id, order_id, client_id, method, amount_asset_key, amount, status, instrument_label, instrument_brand,
            created_at, updated_at, expires_at, row_version)
        VALUES ('a0310000-0000-0000-0000-000000000007', '80000000-0000-0000-0000-000000000031', 'client-031', 'NETBANKING', 'INR', 10000, 'STARTED',
                'Sandbox Bank', 'Visa', '2026-11-24T12:02:00Z', '2026-11-24T12:02:00Z', '2026-11-24T12:12:00Z', 1)$q$);
    IF refused IS DISTINCT FROM 'ck_payment_attempt_netbanking_is_a_bank_name' THEN
        RAISE EXCEPTION 'FAILED: a netbanking payment was given a card brand, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: a netbanking payment has no card brand';

    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.payment_attempt (
            attempt_id, order_id, client_id, method, amount_asset_key, amount, status, instrument_label, instrument_last4,
            created_at, updated_at, expires_at, row_version)
        VALUES ('a0310000-0000-0000-0000-000000000008', '80000000-0000-0000-0000-000000000031', 'client-031', 'NETBANKING', 'INR', 10000, 'STARTED',
                'Sandbox Bank', '1111', '2026-11-24T12:02:00Z', '2026-11-24T12:02:00Z', '2026-11-24T12:12:00Z', 1)$q$);
    IF refused IS DISTINCT FROM 'ck_payment_attempt_netbanking_is_a_bank_name' THEN
        RAISE EXCEPTION 'FAILED: a netbanking payment was given last digits, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: a netbanking payment has no last digits';

    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.payment_attempt (
            attempt_id, order_id, client_id, method, amount_asset_key, amount, status, instrument_label, instrument_issuer_country,
            created_at, updated_at, expires_at, row_version)
        VALUES ('a0310000-0000-0000-0000-000000000009', '80000000-0000-0000-0000-000000000031', 'client-031', 'NETBANKING', 'INR', 10000, 'STARTED',
                'Sandbox Bank', 'IN', '2026-11-24T12:02:00Z', '2026-11-24T12:02:00Z', '2026-11-24T12:12:00Z', 1)$q$);
    IF refused IS DISTINCT FROM 'ck_payment_attempt_issuer_country_on_cards' THEN
        RAISE EXCEPTION 'FAILED: a netbanking payment was given an issuing country, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: nor an issuing country';

    refused := pg_temp.refused_by($q$SELECT pg_temp.waiting_attempt(10, 'NETBANKING', 'Bank 4111 1111 1111 1111', 'BANK_APPROVAL')$q$);
    IF refused IS DISTINCT FROM 'payment_attempt_instrument_label_check' THEN
        RAISE EXCEPTION 'FAILED: a netbanking payment was kept under a label that looks like a card number, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: nothing that looks like a card number is kept for a bank either';

    -- What an attempt is for never changes, the bank included, as before.
    BEGIN
        UPDATE gateway.payment_attempt SET instrument_label = 'Sandbox Bank (low balance)', row_version = 3
         WHERE attempt_id = 'a0310000-0000-0000-0000-000000000001';
        RAISE EXCEPTION 'FAILED: the bank of a payment was changed';
    EXCEPTION WHEN SQLSTATE 'PA002' THEN
        RAISE NOTICE 'ok: the bank of a payment never changes';
    END;

    BEGIN
        UPDATE gateway.payment_attempt SET method = 'UPI', row_version = 3
         WHERE attempt_id = 'a0310000-0000-0000-0000-000000000001';
        RAISE EXCEPTION 'FAILED: a netbanking payment was changed into another method';
    EXCEPTION WHEN SQLSTATE 'PA002' THEN
        RAISE NOTICE 'ok: the method of a payment never changes';
    END;

    -- A netbanking payment goes on as any other does: the customer approves, and the money is taken.
    UPDATE gateway.payment_attempt SET status = 'AUTHORIZED', updated_at = '2026-11-24T12:02:00Z', row_version = 3
     WHERE attempt_id = 'a0310000-0000-0000-0000-000000000001';
    INSERT INTO gateway.payment_attempt_event (attempt_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES ('a0310000-0000-0000-0000-000000000001', 3, 'AWAITING_AUTHENTICATION', 'AUTHORIZED', '2026-11-24T12:02:00Z', 'AUTHORIZED');
    SET CONSTRAINTS gateway.payment_attempt_matches_history IMMEDIATE;
    SET CONSTRAINTS gateway.payment_attempt_matches_history DEFERRED;
    UPDATE gateway.payment_attempt
       SET status = 'CAPTURED', updated_at = '2026-11-24T12:03:00Z', captured_at = '2026-11-24T12:03:00Z', provider_payment_id = 'gp_pay_031', row_version = 4
     WHERE attempt_id = 'a0310000-0000-0000-0000-000000000001';
    INSERT INTO gateway.payment_attempt_event (attempt_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES ('a0310000-0000-0000-0000-000000000001', 4, 'AUTHORIZED', 'CAPTURED', '2026-11-24T12:03:00Z', 'CAPTURED');
    SET CONSTRAINTS gateway.payment_attempt_matches_history IMMEDIATE;
    SET CONSTRAINTS gateway.payment_attempt_matches_history DEFERRED;
    RAISE NOTICE 'ok: a netbanking payment is approved at the bank, authorised and captured like any other';
END $$;

SET CONSTRAINTS ALL IMMEDIATE;

ROLLBACK;
