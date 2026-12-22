-- Constraint tests for 032_bank_transfer. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/032_bank_transfer_constraints.sql

BEGIN;

INSERT INTO gateway.asset (asset_key, kind, code, network, scale, network_fee_asset_key, name) VALUES
    ('INR', 'FIAT', 'INR', NULL, 2, NULL, 'Indian Rupee'),
    ('USD', 'FIAT', 'USD', NULL, 2, NULL, 'US Dollar'),
    ('ETH@ethereum', 'CRYPTO', 'ETH', 'ethereum', 18, 'ETH@ethereum', 'Ether'),
    ('USDC@ethereum', 'CRYPTO', 'USDC', 'ethereum', 6, 'ETH@ethereum', 'USD Coin on Ethereum')
ON CONFLICT (asset_key) DO NOTHING;
INSERT INTO gateway.api_client (client_id, display_name, key_sha256) VALUES
    ('client-032', 'Test client', repeat('3', 64)),
    ('client-033', 'Other client', repeat('4', 64));

-- Identifiers by number: an order, its quote, an attempt, a credit, and the account made for an attempt.
CREATE FUNCTION pg_temp.order_id(n INT) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$ SELECT ('80000000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid $$;
CREATE FUNCTION pg_temp.quote_id(n INT) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$ SELECT ('70000000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid $$;
CREATE FUNCTION pg_temp.attempt_id(n INT) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$ SELECT ('a0320000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid $$;
CREATE FUNCTION pg_temp.credit_id(n INT) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$ SELECT ('b0320000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid $$;
CREATE FUNCTION pg_temp.account(n INT) RETURNS TEXT LANGUAGE sql IMMUTABLE AS $$ SELECT '10000000000000' || lpad(n::text, 2, '0') $$;

-- An order (number n) in the given status, to be paid by the given deadline. A closed one has its history too.
CREATE FUNCTION pg_temp.order_with(n INT, p_status TEXT, p_deadline TIMESTAMPTZ) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.quote (
        quote_id, client_id, source_asset_key, source_amount, service_fee, net_source_amount,
        destination_asset_key, gross_destination_amount, network_fee, destination_amount,
        market_rate, customer_rate, pivot_asset_key, pivot_amount, price_path, pricing_policy_version, created_at, expires_at)
    VALUES (pg_temp.quote_id(n), 'client-032', 'INR', 10000, 150, 9850,
            'USDC@ethereum', 115.64885, 1.5, 114.14885, 0.0118, 0.011741, 'USD', 118, '[]', 'test',
            '2026-11-24T12:00:00Z', '2026-11-24T12:01:00Z');
    INSERT INTO gateway.payment_order (
        order_id, client_id, customer_id, quote_id, destination_address, status, payment_deadline, created_at, updated_at)
    VALUES (pg_temp.order_id(n), 'client-032', 'cust_verified', pg_temp.quote_id(n), '0x1111111111111111111111111111111111111111',
            p_status, p_deadline, '2026-11-24T12:00:00Z', '2026-11-24T12:00:00Z');
    INSERT INTO gateway.order_event (order_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.order_id(n), 1, NULL, 'AWAITING_FIAT_PAYMENT', '2026-11-24T12:00:00Z', 'ORDER_CREATED');
    INSERT INTO gateway.order_event (order_id, sequence, from_status, to_status, occurred_at, reason)
    SELECT pg_temp.order_id(n), 2, 'AWAITING_FIAT_PAYMENT', p_status, '2026-11-24T12:03:00Z', 'ORDER_EXPIRED'
     WHERE p_status <> 'AWAITING_FIAT_PAYMENT';
$$;

-- An attempt (number n) of an order, by the given method and with the given reference (for a bank transfer, its account), that has started
-- and is waiting: for the customer's approval, or for the money.
CREATE FUNCTION pg_temp.attempt_of(n INT, order_no INT, p_method TEXT, label TEXT, reference TEXT, challenge TEXT, expires TIMESTAMPTZ) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.payment_attempt (
        attempt_id, order_id, client_id, method, amount_asset_key, amount, status, instrument_label, rail_reference,
        challenge_kind, challenge_max_tries, challenge_tries_used, created_at, updated_at, expires_at, row_version)
    VALUES (pg_temp.attempt_id(n), pg_temp.order_id(order_no), 'client-032', p_method, 'INR', 10000, 'AWAITING_AUTHENTICATION', label, reference,
            challenge, 1, 0, '2026-11-24T12:01:00Z', '2026-11-24T12:01:00Z', expires, 2);
    INSERT INTO gateway.payment_attempt_event (attempt_id, sequence, from_status, to_status, occurred_at, reason) VALUES
        (pg_temp.attempt_id(n), 1, NULL, 'STARTED', '2026-11-24T12:01:00Z', 'ATTEMPT_STARTED'),
        (pg_temp.attempt_id(n), 2, 'STARTED', 'AWAITING_AUTHENTICATION', '2026-11-24T12:01:00Z', 'AUTHENTICATION_REQUIRED');
$$;

-- A bank transfer of order 1 waiting for its money, in the account numbered as the attempt, until 12:15.
CREATE FUNCTION pg_temp.transfer_attempt(n INT) RETURNS VOID LANGUAGE sql AS $$
    SELECT pg_temp.attempt_of(n, 1, 'BANK_TRANSFER', 'Bank transfer', pg_temp.account(n), 'BANK_TRANSFER', '2026-11-24T12:15:00Z');
$$;

-- A credit (number n) the bank reported: to the given account, for the given amount and asset, at the given time. Stored as received, with its first step.
CREATE FUNCTION pg_temp.received_credit(n INT, p_account TEXT, p_amount NUMERIC, received TIMESTAMPTZ, p_asset TEXT DEFAULT 'INR') RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.bank_credit (
        credit_id, bank_credit_id, account_number, amount_asset_key, amount, network, sender_label, received_at, status, created_at, updated_at, row_version)
    VALUES (pg_temp.credit_id(n), 'BANK-' || n, p_account, p_asset, p_amount, 'IMPS', 'A Sender xxxx1234', received, 'RECEIVED',
            received + interval '5 seconds', received + interval '5 seconds', 1);
    INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.credit_id(n), 1, NULL, 'RECEIVED', received + interval '5 seconds', 'CREDIT_RECEIVED');
$$;

-- Credit n is matched to attempt m, of order k and merchant c, with its step.
CREATE FUNCTION pg_temp.match_credit(n INT, attempt_no INT, order_no INT, merchant TEXT) RETURNS VOID LANGUAGE sql AS $$
    UPDATE gateway.bank_credit
       SET status = 'MATCHED', attempt_id = pg_temp.attempt_id(attempt_no), order_id = pg_temp.order_id(order_no), client_id = merchant,
           updated_at = '2026-11-24T12:12:00Z', row_version = row_version + 1
     WHERE credit_id = pg_temp.credit_id(n);
    INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.credit_id(n), 2, 'RECEIVED', 'MATCHED', '2026-11-24T12:12:00Z', 'MATCHED_TO_PAYMENT');
$$;

-- Credit n is held, to be sent back, for the given reason, naming the given attempt (of order 1 and client-032) or none.
CREATE FUNCTION pg_temp.hold_credit(n INT, p_reason TEXT, attempt_no INT) RETURNS VOID LANGUAGE sql AS $$
    UPDATE gateway.bank_credit
       SET status = 'TO_RETURN', return_reason = p_reason,
           attempt_id = CASE WHEN attempt_no IS NULL THEN NULL ELSE pg_temp.attempt_id(attempt_no) END,
           order_id = CASE WHEN attempt_no IS NULL THEN NULL ELSE pg_temp.order_id(1) END,
           client_id = CASE WHEN attempt_no IS NULL THEN NULL ELSE 'client-032' END,
           updated_at = '2026-11-24T12:12:00Z', row_version = row_version + 1
     WHERE credit_id = pg_temp.credit_id(n);
    INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.credit_id(n), 2, 'RECEIVED', 'TO_RETURN', '2026-11-24T12:12:00Z', p_reason);
$$;

-- Credit n, held, is sent back, with the bank's reference for it.
CREATE FUNCTION pg_temp.return_credit(n INT, reference TEXT) RETURNS VOID LANGUAGE sql AS $$
    UPDATE gateway.bank_credit
       SET status = 'RETURNED', return_reference = reference, returned_at = '2026-11-24T12:20:00Z',
           updated_at = '2026-11-24T12:20:00Z', row_version = row_version + 1
     WHERE credit_id = pg_temp.credit_id(n);
    INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.credit_id(n), 3, 'TO_RETURN', 'RETURNED', '2026-11-24T12:20:00Z', 'RETURNED_TO_SENDER');
$$;

-- Runs the statement and says which constraint refused it (a check, a unique index or a foreign key), or NULL if nothing did. A refusal must be by
-- the rule meant, not just by some rule, so each case below names the constraint that has to be the one.
CREATE FUNCTION pg_temp.refused_by(statement TEXT) RETURNS TEXT LANGUAGE plpgsql AS $$
DECLARE
    violated TEXT;
BEGIN
    EXECUTE statement;
    RETURN NULL;
EXCEPTION WHEN check_violation OR unique_violation OR foreign_key_violation THEN
    GET STACKED DIAGNOSTICS violated = CONSTRAINT_NAME;
    RETURN violated;
END $$;

-- Runs the statement and says what refused it, the error code and its message (for a rule kept by a trigger), or NULL if nothing did.
CREATE FUNCTION pg_temp.refusal(statement TEXT) RETURNS TEXT LANGUAGE plpgsql AS $$
BEGIN
    EXECUTE statement;
    RETURN NULL;
EXCEPTION WHEN OTHERS THEN
    RETURN SQLSTATE || ' ' || SQLERRM;
END $$;

-- Credit n, matched, is applied to its payment, with its step.
CREATE FUNCTION pg_temp.apply_credit(n INT) RETURNS VOID LANGUAGE sql AS $$
    UPDATE gateway.bank_credit
       SET status = 'APPLIED', updated_at = '2026-11-24T12:13:00Z', row_version = row_version + 1
     WHERE credit_id = pg_temp.credit_id(n);
    INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.credit_id(n), 3, 'MATCHED', 'APPLIED', '2026-11-24T12:13:00Z', 'APPLIED_TO_PAYMENT');
$$;

-- A credit (number n) the bank reported in the shape given: its identifier, the account it went to, the network and the sender. Stored as
-- received, with its first step.
CREATE FUNCTION pg_temp.shaped_credit(n INT, p_bank_id TEXT, p_account TEXT, p_network TEXT, p_sender TEXT) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.bank_credit (
        credit_id, bank_credit_id, account_number, amount_asset_key, amount, network, sender_label, received_at, status, created_at, updated_at, row_version)
    VALUES (pg_temp.credit_id(n), p_bank_id, p_account, 'INR', 10000, p_network, p_sender, '2026-11-24T12:10:00Z', 'RECEIVED',
            '2026-11-24T12:10:05Z', '2026-11-24T12:10:05Z', 1);
    INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.credit_id(n), 1, NULL, 'RECEIVED', '2026-11-24T12:10:05Z', 'CREDIT_RECEIVED');
$$;

-- The statement must be refused by the very constraint named (a check, a unique index or a foreign key); anything else is a failure, and says so.
CREATE FUNCTION pg_temp.must_refuse(what TEXT, rule TEXT, statement TEXT) RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    refused TEXT := pg_temp.refused_by(statement);
BEGIN
    IF refused IS DISTINCT FROM rule THEN
        RAISE EXCEPTION 'FAILED: % was kept, or refused by the wrong rule (%)', what, refused;
    END IF;
END $$;

-- The statement must be refused by a trigger, with an error code and message that fit the pattern (as for LIKE).
CREATE FUNCTION pg_temp.must_refuse_with(what TEXT, pattern TEXT, statement TEXT) RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    refused TEXT := pg_temp.refusal(statement);
BEGIN
    IF refused IS NULL OR refused NOT LIKE pattern THEN
        RAISE EXCEPTION 'FAILED: % was kept, or refused by the wrong rule (%)', what, refused;
    END IF;
END $$;

-- The statement must be kept: nothing refuses it.
CREATE FUNCTION pg_temp.must_keep(what TEXT, statement TEXT) RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    refused TEXT := pg_temp.refusal(statement);
BEGIN
    IF refused IS NOT NULL THEN
        RAISE EXCEPTION 'FAILED: % was refused (%)', what, refused;
    END IF;
END $$;

SELECT pg_temp.order_with(1, 'AWAITING_FIAT_PAYMENT', '2026-11-24T12:15:00Z');
SELECT pg_temp.order_with(2, 'AWAITING_FIAT_PAYMENT', '2026-11-24T12:05:00Z'); -- its deadline passes before the money below arrives
SELECT pg_temp.order_with(3, 'EXPIRED', '2026-11-24T12:20:00Z');
SELECT pg_temp.order_with(4, 'AWAITING_FIAT_PAYMENT', '2026-11-24T12:15:00Z'); -- another order, for a payment that is refunded after it is taken

-- Fixtures are consistent, so checking the history at commit passes for them.
SELECT pg_temp.transfer_attempt(1);
SELECT pg_temp.attempt_of(2, 1, 'UPI', 'success@sandbox', 'rail2abc', 'UPI_APPROVAL', '2026-11-24T12:11:00Z');
SET CONSTRAINTS gateway.payment_attempt_matches_history IMMEDIATE;
SET CONSTRAINTS gateway.payment_attempt_matches_history DEFERRED;

-- An attempt by bank transfer ----------------------------------------------------------------------------------------------------------

DO $$
DECLARE
    refused TEXT;
BEGIN
    IF (SELECT array_agg(method || ':' || challenge_kind || ':' || rail_reference ORDER BY attempt_id) FROM gateway.payment_attempt WHERE client_id = 'client-032')
       IS DISTINCT FROM ARRAY['BANK_TRANSFER:BANK_TRANSFER:1000000000000001', 'UPI:UPI_APPROVAL:rail2abc'] THEN
        RAISE EXCEPTION 'FAILED: a payment by bank transfer waiting for its money, and a UPI one waiting for its app, were not kept as given';
    END IF;
    RAISE NOTICE 'ok: a payment by bank transfer may wait for its money, with the account made for it, next to the earlier methods';

    refused := pg_temp.refused_by($q$SELECT pg_temp.attempt_of(3, 1, 'WALLET', 'Sandbox Wallet', 'wallet3abc', 'OTP', '2026-11-24T12:11:00Z')$q$);
    IF refused IS DISTINCT FROM 'payment_attempt_method_check' THEN
        RAISE EXCEPTION 'FAILED: a method that is not allowed was kept or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: a method must be one of the allowed ones';

    refused := pg_temp.refused_by($q$SELECT pg_temp.attempt_of(3, 1, 'UPI', 'success@sandbox', 'rail3abc', 'SMS_LINK', '2026-11-24T12:11:00Z')$q$);
    IF refused IS DISTINCT FROM 'payment_attempt_challenge_kind_check' THEN
        RAISE EXCEPTION 'FAILED: a kind of wait that is not allowed was kept or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: a kind of wait must be one of the allowed ones';

    -- Only a bank transfer waits for a transfer, and it waits for nothing else.
    refused := pg_temp.refused_by($q$SELECT pg_temp.attempt_of(3, 1, 'UPI', 'success@sandbox', 'rail3abc', 'BANK_TRANSFER', '2026-11-24T12:11:00Z')$q$);
    IF refused IS DISTINCT FROM 'ck_payment_attempt_transfer_challenge_is_bank_transfer' THEN
        RAISE EXCEPTION 'FAILED: a UPI payment was made to wait for a transfer, or refused by the wrong rule (%)', refused;
    END IF;
    refused := pg_temp.refused_by($q$SELECT pg_temp.attempt_of(3, 1, 'CARD', 'Visa ····1111', 'card3abc', 'BANK_TRANSFER', '2026-11-24T12:11:00Z')$q$);
    IF refused IS DISTINCT FROM 'ck_payment_attempt_transfer_challenge_is_bank_transfer' THEN
        RAISE EXCEPTION 'FAILED: a card payment was made to wait for a transfer, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: only a payment by bank transfer waits for a transfer';

    refused := pg_temp.refused_by($q$SELECT pg_temp.attempt_of(3, 1, 'BANK_TRANSFER', 'Bank transfer', '1000000000000003', 'OTP', '2026-11-24T12:11:00Z')$q$);
    IF refused IS DISTINCT FROM 'ck_payment_attempt_transfer_challenge_is_bank_transfer' THEN
        RAISE EXCEPTION 'FAILED: a bank transfer was made to wait for a code, or refused by the wrong rule (%)', refused;
    END IF;
    refused := pg_temp.refused_by($q$SELECT pg_temp.attempt_of(3, 1, 'BANK_TRANSFER', 'Bank transfer', '1000000000000003', 'BANK_APPROVAL', '2026-11-24T12:11:00Z')$q$);
    IF refused IS DISTINCT FROM 'ck_payment_attempt_bank_approval_is_netbanking' THEN -- netbanking's own rule, which is as true as it was
        RAISE EXCEPTION 'FAILED: a bank transfer was made to wait for a bank''s approval, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: a bank transfer waits for nothing but its money';

    -- A bank transfer is an account and nothing of the customer's bank: no brand, no last digits, no issuing country.
    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.payment_attempt (
            attempt_id, order_id, client_id, method, amount_asset_key, amount, status, instrument_label, instrument_brand,
            created_at, updated_at, expires_at, row_version)
        VALUES (pg_temp.attempt_id(4), pg_temp.order_id(1), 'client-032', 'BANK_TRANSFER', 'INR', 10000, 'STARTED', 'Bank transfer', 'Visa',
                '2026-11-24T12:02:00Z', '2026-11-24T12:02:00Z', '2026-11-24T12:12:00Z', 1)$q$);
    IF refused IS DISTINCT FROM 'ck_payment_attempt_bank_transfer_has_no_card_details' THEN
        RAISE EXCEPTION 'FAILED: a bank transfer was given a card brand, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: a bank transfer has no card brand';

    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.payment_attempt (
            attempt_id, order_id, client_id, method, amount_asset_key, amount, status, instrument_label, instrument_last4,
            created_at, updated_at, expires_at, row_version)
        VALUES (pg_temp.attempt_id(4), pg_temp.order_id(1), 'client-032', 'BANK_TRANSFER', 'INR', 10000, 'STARTED', 'Bank transfer', '1111',
                '2026-11-24T12:02:00Z', '2026-11-24T12:02:00Z', '2026-11-24T12:12:00Z', 1)$q$);
    IF refused IS DISTINCT FROM 'ck_payment_attempt_bank_transfer_has_no_card_details' THEN
        RAISE EXCEPTION 'FAILED: a bank transfer was given last digits, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: a bank transfer has no last digits';

    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.payment_attempt (
            attempt_id, order_id, client_id, method, amount_asset_key, amount, status, instrument_label, instrument_issuer_country,
            created_at, updated_at, expires_at, row_version)
        VALUES (pg_temp.attempt_id(4), pg_temp.order_id(1), 'client-032', 'BANK_TRANSFER', 'INR', 10000, 'STARTED', 'Bank transfer', 'IN',
                '2026-11-24T12:02:00Z', '2026-11-24T12:02:00Z', '2026-11-24T12:12:00Z', 1)$q$);
    IF refused IS DISTINCT FROM 'ck_payment_attempt_issuer_country_on_cards' THEN
        RAISE EXCEPTION 'FAILED: a bank transfer was given an issuing country, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: nor an issuing country';

    -- The account is a number of 9 to 18 digits, once one has been made.
    refused := pg_temp.refused_by($q$SELECT pg_temp.attempt_of(5, 1, 'BANK_TRANSFER', 'Bank transfer', 'ACCT-0001', 'BANK_TRANSFER', '2026-11-24T12:11:00Z')$q$);
    IF refused IS DISTINCT FROM 'ck_payment_attempt_bank_transfer_account' THEN
        RAISE EXCEPTION 'FAILED: an account that is not a number was kept, or refused by the wrong rule (%)', refused;
    END IF;
    refused := pg_temp.refused_by($q$SELECT pg_temp.attempt_of(5, 1, 'BANK_TRANSFER', 'Bank transfer', 'ABCD123456789', 'BANK_TRANSFER', '2026-11-24T12:11:00Z')$q$);
    IF refused IS DISTINCT FROM 'ck_payment_attempt_bank_transfer_account' THEN
        RAISE EXCEPTION 'FAILED: an account with letters in it was kept, or refused by the wrong rule (%)', refused;
    END IF;
    refused := pg_temp.refused_by($q$SELECT pg_temp.attempt_of(5, 1, 'BANK_TRANSFER', 'Bank transfer', '12345678', 'BANK_TRANSFER', '2026-11-24T12:11:00Z')$q$);
    IF refused IS DISTINCT FROM 'ck_payment_attempt_bank_transfer_account' THEN
        RAISE EXCEPTION 'FAILED: an account of 8 digits was kept, or refused by the wrong rule (%)', refused;
    END IF;
    refused := pg_temp.refused_by($q$SELECT pg_temp.attempt_of(5, 1, 'BANK_TRANSFER', 'Bank transfer', '1234567890123456789', 'BANK_TRANSFER', '2026-11-24T12:11:00Z')$q$);
    IF refused IS DISTINCT FROM 'ck_payment_attempt_bank_transfer_account' THEN
        RAISE EXCEPTION 'FAILED: an account of 19 digits was kept, or refused by the wrong rule (%)', refused;
    END IF;
    PERFORM pg_temp.attempt_of(5, 1, 'BANK_TRANSFER', 'Bank transfer', '123456789', 'BANK_TRANSFER', '2026-11-24T12:11:00Z');
    PERFORM pg_temp.attempt_of(6, 1, 'BANK_TRANSFER', 'Bank transfer', '123456789012345678', 'BANK_TRANSFER', '2026-11-24T12:11:00Z');
    RAISE NOTICE 'ok: a bank transfer''s account is a number of 9 to 18 digits';

    -- An account is made for one attempt, and money is matched to its payment by it. Another method may use the same reference.
    refused := pg_temp.refused_by($q$SELECT pg_temp.attempt_of(7, 1, 'BANK_TRANSFER', 'Bank transfer', '1000000000000001', 'BANK_TRANSFER', '2026-11-24T12:11:00Z')$q$);
    IF refused IS DISTINCT FROM 'ux_payment_attempt_transfer_account' THEN
        RAISE EXCEPTION 'FAILED: one account was made for two bank transfers, or refused by the wrong rule (%)', refused;
    END IF;
    refused := pg_temp.refused_by($q$SELECT pg_temp.attempt_of(7, 2, 'BANK_TRANSFER', 'Bank transfer', '1000000000000001', 'BANK_TRANSFER', '2026-11-24T12:11:00Z')$q$);
    IF refused IS DISTINCT FROM 'ux_payment_attempt_transfer_account' THEN
        RAISE EXCEPTION 'FAILED: one account was made for bank transfers of two orders, or refused by the wrong rule (%)', refused;
    END IF;
    PERFORM pg_temp.attempt_of(7, 1, 'CARD', 'Visa ····1111', '1000000000000001', 'OTP', '2026-11-24T12:11:00Z');
    RAISE NOTICE 'ok: an account is made for one bank transfer only';

    -- What a payment is for never changes, the account included, as before.
    BEGIN
        UPDATE gateway.payment_attempt SET method = 'UPI', row_version = 3 WHERE attempt_id = pg_temp.attempt_id(1);
        RAISE EXCEPTION 'FAILED: a bank transfer was turned into a UPI payment';
    EXCEPTION WHEN SQLSTATE 'PA002' THEN
        RAISE NOTICE 'ok: what a payment is for never changes';
    END;
END $$;

-- A credit the bank reported ------------------------------------------------------------------------------------------------------------

SELECT pg_temp.received_credit(1, pg_temp.account(1), 10000, '2026-11-24T12:10:00Z');
SET CONSTRAINTS gateway.bank_credit_matches_history, gateway.bank_credit_event_matches_history IMMEDIATE;
SET CONSTRAINTS gateway.bank_credit_matches_history, gateway.bank_credit_event_matches_history DEFERRED;

DO $$
DECLARE
    refused TEXT;
BEGIN
    IF (SELECT (status, amount, network, row_version)::text FROM gateway.bank_credit WHERE credit_id = pg_temp.credit_id(1)) IS DISTINCT FROM '(RECEIVED,10000.000000000000000000,IMPS,1)'
       OR (SELECT count(*) FROM gateway.bank_credit_event WHERE credit_id = pg_temp.credit_id(1) AND sequence = 1 AND to_status = 'RECEIVED') <> 1 THEN
        RAISE EXCEPTION 'FAILED: a credit was not kept as received, at its first version, with its first step';
    END IF;
    RAISE NOTICE 'ok: a credit the bank reported is kept as received, with its first step';

    -- What the bank reports is of a known shape.
    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.bank_credit (credit_id, bank_credit_id, account_number, amount_asset_key, amount, network, received_at, status, created_at, updated_at, row_version)
        VALUES (pg_temp.credit_id(2), 'bad id!', pg_temp.account(2), 'INR', 10000, 'IMPS', '2026-11-24T12:10:00Z', 'RECEIVED', '2026-11-24T12:10:05Z', '2026-11-24T12:10:05Z', 1)$q$);
    IF refused IS DISTINCT FROM 'bank_credit_bank_credit_id_check' THEN
        RAISE EXCEPTION 'FAILED: a bank identifier with a space in it was kept, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: the bank''s identifier for a credit is letters, digits, hyphens and underscores';

    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.bank_credit (credit_id, bank_credit_id, account_number, amount_asset_key, amount, network, received_at, status, created_at, updated_at, row_version)
        VALUES (pg_temp.credit_id(2), 'BANK-2', 'ab', 'INR', 10000, 'IMPS', '2026-11-24T12:10:00Z', 'RECEIVED', '2026-11-24T12:10:05Z', '2026-11-24T12:10:05Z', 1)$q$);
    IF refused IS DISTINCT FROM 'bank_credit_account_number_check' THEN
        RAISE EXCEPTION 'FAILED: an account number of 2 characters was kept, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: an account number is 4 to 32 letters or digits';

    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.bank_credit (credit_id, bank_credit_id, account_number, amount_asset_key, amount, network, received_at, status, created_at, updated_at, row_version)
        VALUES (pg_temp.credit_id(2), 'BANK-2', pg_temp.account(2), 'INR', 0, 'IMPS', '2026-11-24T12:10:00Z', 'RECEIVED', '2026-11-24T12:10:05Z', '2026-11-24T12:10:05Z', 1)$q$);
    IF refused IS DISTINCT FROM 'bank_credit_amount_check' THEN
        RAISE EXCEPTION 'FAILED: a credit of nothing was kept, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: a credit is for a positive amount';

    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.bank_credit (credit_id, bank_credit_id, account_number, amount_asset_key, amount, network, received_at, status, created_at, updated_at, row_version)
        VALUES (pg_temp.credit_id(2), 'BANK-2', pg_temp.account(2), 'INR', 10000, 'SWIFT', '2026-11-24T12:10:00Z', 'RECEIVED', '2026-11-24T12:10:05Z', '2026-11-24T12:10:05Z', 1)$q$);
    IF refused IS DISTINCT FROM 'bank_credit_network_check' THEN
        RAISE EXCEPTION 'FAILED: a credit over a network the gateway does not know was kept, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: a credit came over IMPS, NEFT or RTGS';

    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.bank_credit (credit_id, bank_credit_id, account_number, amount_asset_key, amount, network, received_at, status, created_at, updated_at, row_version)
        VALUES (pg_temp.credit_id(2), 'BANK-2', pg_temp.account(2), 'EUR', 10000, 'IMPS', '2026-11-24T12:10:00Z', 'RECEIVED', '2026-11-24T12:10:05Z', '2026-11-24T12:10:05Z', 1)$q$);
    IF refused IS DISTINCT FROM 'bank_credit_amount_asset_key_fkey' THEN
        RAISE EXCEPTION 'FAILED: a credit in an asset the gateway does not know was kept, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: a credit is in an asset the gateway has';

    -- The sender is kept as the bank gives it, masked, and never as a full account number.
    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.bank_credit (credit_id, bank_credit_id, account_number, amount_asset_key, amount, network, sender_label, received_at, status, created_at, updated_at, row_version)
        VALUES (pg_temp.credit_id(2), 'BANK-2', pg_temp.account(2), 'INR', 10000, 'IMPS', 'A Sender 4111 1111 1111 1111', '2026-11-24T12:10:00Z', 'RECEIVED', '2026-11-24T12:10:05Z', '2026-11-24T12:10:05Z', 1)$q$);
    IF refused IS DISTINCT FROM 'bank_credit_sender_label_check' THEN
        RAISE EXCEPTION 'FAILED: a sender kept as a full account number, or refused by the wrong rule (%)', refused;
    END IF;
    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.bank_credit (credit_id, bank_credit_id, account_number, amount_asset_key, amount, network, sender_label, received_at, status, created_at, updated_at, row_version)
        VALUES (pg_temp.credit_id(2), 'BANK-2', pg_temp.account(2), 'INR', 10000, 'IMPS', '', '2026-11-24T12:10:00Z', 'RECEIVED', '2026-11-24T12:10:05Z', '2026-11-24T12:10:05Z', 1)$q$);
    IF refused IS DISTINCT FROM 'bank_credit_sender_label_check' THEN
        RAISE EXCEPTION 'FAILED: an empty sender was kept, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: a sender is a short masked label, never a full account number';

    -- A credit the bank reports twice is one credit.
    refused := pg_temp.refused_by($q$SELECT pg_temp.received_credit(2, pg_temp.account(2), 10000, '2026-11-24T12:10:00Z')$q$);
    IF refused IS NOT NULL THEN
        RAISE EXCEPTION 'FAILED: a second credit was refused by %', refused;
    END IF;
    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.bank_credit (credit_id, bank_credit_id, account_number, amount_asset_key, amount, network, received_at, status, created_at, updated_at, row_version)
        VALUES (pg_temp.credit_id(3), 'BANK-2', pg_temp.account(2), 'INR', 10000, 'IMPS', '2026-11-24T12:10:00Z', 'RECEIVED', '2026-11-24T12:10:05Z', '2026-11-24T12:10:05Z', 1)$q$);
    IF refused IS DISTINCT FROM 'bank_credit_bank_credit_id_key' THEN
        RAISE EXCEPTION 'FAILED: a credit with the bank identifier of another was kept, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: a credit the bank reports twice is kept once';

    -- A credit is stored as the bank reported it: received, at its first version.
    refused := pg_temp.refusal($q$
        INSERT INTO gateway.bank_credit (credit_id, bank_credit_id, account_number, amount_asset_key, amount, network, received_at, status, created_at, updated_at, row_version)
        VALUES (pg_temp.credit_id(3), 'BANK-3', pg_temp.account(3), 'INR', 10000, 'IMPS', '2026-11-24T12:10:00Z', 'TO_RETURN', '2026-11-24T12:10:05Z', '2026-11-24T12:10:05Z', 1)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC002 %' THEN
        RAISE EXCEPTION 'FAILED: a credit was first stored already decided (%)', refused;
    END IF;
    refused := pg_temp.refusal($q$
        INSERT INTO gateway.bank_credit (credit_id, bank_credit_id, account_number, amount_asset_key, amount, network, received_at, status, created_at, updated_at, row_version)
        VALUES (pg_temp.credit_id(3), 'BANK-3', pg_temp.account(3), 'INR', 10000, 'IMPS', '2026-11-24T12:10:00Z', 'RECEIVED', '2026-11-24T12:10:05Z', '2026-11-24T12:10:05Z', 2)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC002 %' THEN
        RAISE EXCEPTION 'FAILED: a credit was first stored at a later version (%)', refused;
    END IF;
    RAISE NOTICE 'ok: a credit is first stored as the bank reported it, received, at version 1';
END $$;

-- What the bank reports, shape by shape ---------------------------------------------------------------------------------------------------------

DO $$
DECLARE
    odd TEXT;
BEGIN
    -- A bank identifier begins with a letter or a digit, goes on with letters, digits, hyphens and underscores, and is up to 64 characters.
    FOREACH odd IN ARRAY ARRAY['bad id', '-BANK-79', '_BANK-79', repeat('B', 65)] LOOP
        PERFORM pg_temp.must_refuse('the bank identifier "' || left(odd, 12) || '"', 'bank_credit_bank_credit_id_check',
            format($q$SELECT pg_temp.shaped_credit(79, %L, pg_temp.account(79), 'IMPS', 'A Sender xxxx1234')$q$, odd));
    END LOOP;
    PERFORM pg_temp.must_keep('a bank identifier of 64 characters',
        $q$SELECT pg_temp.shaped_credit(80, repeat('B', 64), pg_temp.account(80), 'IMPS', 'A Sender xxxx1234')$q$);
    PERFORM pg_temp.must_keep('a bank identifier with an underscore and a hyphen in it',
        $q$SELECT pg_temp.shaped_credit(81, 'Bank_81-x', pg_temp.account(81), 'IMPS', 'A Sender xxxx1234')$q$);
    RAISE NOTICE 'ok: a bank identifier is up to 64 characters, does not begin with a hyphen or an underscore, and holds no space';

    -- The network is IMPS, NEFT or RTGS, and no other, UPI included.
    PERFORM pg_temp.must_refuse('a credit over UPI', 'bank_credit_network_check',
        $q$SELECT pg_temp.shaped_credit(79, 'BANK-79', pg_temp.account(79), 'UPI', 'A Sender xxxx1234')$q$);
    PERFORM pg_temp.must_keep('a credit over NEFT', $q$SELECT pg_temp.shaped_credit(82, 'BANK-82', pg_temp.account(82), 'NEFT', 'A Sender xxxx1234')$q$);
    PERFORM pg_temp.must_keep('a credit over RTGS', $q$SELECT pg_temp.shaped_credit(83, 'BANK-83', pg_temp.account(83), 'RTGS', 'A Sender xxxx1234')$q$);
    RAISE NOTICE 'ok: a credit came over IMPS, NEFT or RTGS and over no other network';

    -- An account number is 4 to 32 letters or digits.
    FOREACH odd IN ARRAY ARRAY['abc', 'ABC-1234', repeat('A', 33)] LOOP
        PERFORM pg_temp.must_refuse('the account number "' || left(odd, 12) || '"', 'bank_credit_account_number_check',
            format($q$SELECT pg_temp.shaped_credit(79, 'BANK-79', %L, 'IMPS', 'A Sender xxxx1234')$q$, odd));
    END LOOP;
    PERFORM pg_temp.must_keep('an account number of 4 characters', $q$SELECT pg_temp.shaped_credit(84, 'BANK-84', 'ABCD', 'IMPS', 'A Sender xxxx1234')$q$);
    PERFORM pg_temp.must_keep('an account number of 32 characters', $q$SELECT pg_temp.shaped_credit(85, 'BANK-85', repeat('Z', 32), 'IMPS', 'A Sender xxxx1234')$q$);
    RAISE NOTICE 'ok: an account number is 4 to 32 letters or digits, and no hyphen';

    -- A sender is up to 64 characters, and never a number of 13 digits or more, however it is split.
    FOREACH odd IN ARRAY ARRAY[repeat('S', 65), 'Ref 1234567890123', 'Ref 1234-5678-9012-3'] LOOP
        PERFORM pg_temp.must_refuse('the sender "' || left(odd, 12) || '"', 'bank_credit_sender_label_check',
            format($q$SELECT pg_temp.shaped_credit(79, 'BANK-79', pg_temp.account(79), 'IMPS', %L)$q$, odd));
    END LOOP;
    PERFORM pg_temp.must_keep('a sender of 64 characters', $q$SELECT pg_temp.shaped_credit(86, 'BANK-86', pg_temp.account(86), 'IMPS', repeat('S', 64))$q$);
    PERFORM pg_temp.must_keep('a sender with 12 digits in it', $q$SELECT pg_temp.shaped_credit(87, 'BANK-87', pg_temp.account(87), 'IMPS', 'Ref 123456789012')$q$);
    RAISE NOTICE 'ok: a sender is up to 64 characters and holds no number of 13 digits or more';
END $$;

-- What a credit is never changes ------------------------------------------------------------------------------------------------------

DO $$
DECLARE
    refused TEXT;
BEGIN
    refused := pg_temp.refusal($q$UPDATE gateway.bank_credit SET amount = 9999, row_version = 2 WHERE credit_id = pg_temp.credit_id(1)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC002 %' THEN
        RAISE EXCEPTION 'FAILED: the amount of a credit was changed (%)', refused;
    END IF;
    refused := pg_temp.refusal($q$UPDATE gateway.bank_credit SET account_number = pg_temp.account(9), row_version = 2 WHERE credit_id = pg_temp.credit_id(1)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC002 %' THEN
        RAISE EXCEPTION 'FAILED: the account of a credit was changed (%)', refused;
    END IF;
    refused := pg_temp.refusal($q$UPDATE gateway.bank_credit SET bank_credit_id = 'BANK-X', row_version = 2 WHERE credit_id = pg_temp.credit_id(1)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC002 %' THEN
        RAISE EXCEPTION 'FAILED: the bank''s identifier of a credit was changed (%)', refused;
    END IF;
    refused := pg_temp.refusal($q$UPDATE gateway.bank_credit SET network = 'RTGS', row_version = 2 WHERE credit_id = pg_temp.credit_id(1)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC002 %' THEN
        RAISE EXCEPTION 'FAILED: the network of a credit was changed (%)', refused;
    END IF;
    refused := pg_temp.refusal($q$UPDATE gateway.bank_credit SET sender_label = 'Someone Else', row_version = 2 WHERE credit_id = pg_temp.credit_id(1)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC002 %' THEN
        RAISE EXCEPTION 'FAILED: the sender of a credit was changed (%)', refused;
    END IF;
    refused := pg_temp.refusal($q$UPDATE gateway.bank_credit SET received_at = '2026-11-24T12:01:00Z', row_version = 2 WHERE credit_id = pg_temp.credit_id(1)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC002 %' THEN
        RAISE EXCEPTION 'FAILED: the time a credit arrived was changed (%)', refused;
    END IF;
    PERFORM pg_temp.must_refuse_with('a change to the asset of a credit', 'BC002 %',
        $q$UPDATE gateway.bank_credit SET amount_asset_key = 'USD', row_version = 2 WHERE credit_id = pg_temp.credit_id(1)$q$);
    PERFORM pg_temp.must_refuse_with('a change to when a credit was first kept', 'BC002 %',
        $q$UPDATE gateway.bank_credit SET created_at = '2026-11-24T12:00:00Z', row_version = 2 WHERE credit_id = pg_temp.credit_id(1)$q$);
    PERFORM pg_temp.must_refuse_with('a change to the identifier of a credit', 'BC002 %',
        $q$UPDATE gateway.bank_credit SET credit_id = pg_temp.credit_id(98), row_version = 2 WHERE credit_id = pg_temp.credit_id(1)$q$);
    RAISE NOTICE 'ok: what a credit is never changes';

    refused := pg_temp.refusal($q$UPDATE gateway.bank_credit SET updated_at = '2026-11-24T12:11:00Z' WHERE credit_id = pg_temp.credit_id(1)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC002 %' THEN
        RAISE EXCEPTION 'FAILED: a credit was changed without raising its version (%)', refused;
    END IF;
    refused := pg_temp.refusal($q$UPDATE gateway.bank_credit SET updated_at = '2026-11-24T12:11:00Z', row_version = 5 WHERE credit_id = pg_temp.credit_id(1)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC002 %' THEN
        RAISE EXCEPTION 'FAILED: a credit''s version was raised by more than one (%)', refused;
    END IF;
    RAISE NOTICE 'ok: each change to a credit raises its version by one';
END $$;

-- Which payment a credit may pay ---------------------------------------------------------------------------------------------------------------

SELECT pg_temp.attempt_of(11, 1, 'BANK_TRANSFER', 'Bank transfer', pg_temp.account(11), 'BANK_TRANSFER', '2026-11-24T12:15:00Z');
SELECT pg_temp.attempt_of(12, 1, 'UPI', 'success@sandbox', 'rail12abc', 'UPI_APPROVAL', '2026-11-24T12:15:00Z');
SELECT pg_temp.transfer_attempt(13);
SELECT pg_temp.transfer_attempt(14);
SELECT pg_temp.transfer_attempt(15);
SELECT pg_temp.transfer_attempt(16);
SELECT pg_temp.transfer_attempt(17);
SELECT pg_temp.transfer_attempt(18);
SELECT pg_temp.transfer_attempt(19);
SELECT pg_temp.attempt_of(20, 2, 'BANK_TRANSFER', 'Bank transfer', pg_temp.account(20), 'BANK_TRANSFER', '2026-11-24T12:20:00Z'); -- the order's deadline is 12:05
SELECT pg_temp.attempt_of(21, 3, 'BANK_TRANSFER', 'Bank transfer', pg_temp.account(21), 'BANK_TRANSFER', '2026-11-24T12:20:00Z'); -- the order is closed
-- Attempt 17 timed out.
UPDATE gateway.payment_attempt SET status = 'EXPIRED', decline_code = 'TIMED_OUT', updated_at = '2026-11-24T12:16:00Z', row_version = 3
 WHERE attempt_id = pg_temp.attempt_id(17);

DO $$
DECLARE
    refused TEXT;
BEGIN
    -- Money pays only the bank transfer whose account it was sent to.
    PERFORM pg_temp.received_credit(11, pg_temp.account(99), 10000, '2026-11-24T12:10:00Z');
    refused := pg_temp.refusal($q$SELECT pg_temp.match_credit(11, 11, 1, 'client-032')$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC003 %is not the bank transfer of account%' THEN
        RAISE EXCEPTION 'FAILED: money sent to another account was matched to a payment (%)', refused;
    END IF;
    RAISE NOTICE 'ok: money pays only the bank transfer whose account it was sent to';

    PERFORM pg_temp.received_credit(12, 'rail12abc', 10000, '2026-11-24T12:10:00Z');
    refused := pg_temp.refusal($q$SELECT pg_temp.match_credit(12, 12, 1, 'client-032')$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC003 %is not the bank transfer of account%' THEN
        RAISE EXCEPTION 'FAILED: money was matched to a payment that was not a bank transfer (%)', refused;
    END IF;
    RAISE NOTICE 'ok: and only a bank transfer';

    PERFORM pg_temp.received_credit(13, pg_temp.account(13), 10000, '2026-11-24T12:10:00Z');
    refused := pg_temp.refusal($q$SELECT pg_temp.match_credit(13, 13, 2, 'client-032')$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC003 %is not the bank transfer of account%' THEN
        RAISE EXCEPTION 'FAILED: money was matched to a payment under another order (%)', refused;
    END IF;
    PERFORM pg_temp.received_credit(14, pg_temp.account(14), 10000, '2026-11-24T12:10:00Z');
    refused := pg_temp.refusal($q$SELECT pg_temp.match_credit(14, 14, 1, 'client-033')$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC003 %is not the bank transfer of account%' THEN
        RAISE EXCEPTION 'FAILED: money was matched to a payment under another merchant (%)', refused;
    END IF;
    RAISE NOTICE 'ok: of the same order and merchant';

    -- For exactly the amount asked, in the asset asked.
    PERFORM pg_temp.received_credit(15, pg_temp.account(15), 9999.99, '2026-11-24T12:10:00Z');
    refused := pg_temp.refusal($q$SELECT pg_temp.match_credit(15, 15, 1, 'client-032')$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC003 %asks for exactly%' THEN
        RAISE EXCEPTION 'FAILED: money for less than the amount asked was matched to a payment (%)', refused;
    END IF;
    PERFORM pg_temp.received_credit(22, pg_temp.account(15), 10000.01, '2026-11-24T12:10:00Z');
    refused := pg_temp.refusal($q$SELECT pg_temp.match_credit(22, 15, 1, 'client-032')$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC003 %asks for exactly%' THEN
        RAISE EXCEPTION 'FAILED: money for more than the amount asked was matched to a payment (%)', refused;
    END IF;
    PERFORM pg_temp.received_credit(16, pg_temp.account(16), 10000, '2026-11-24T12:10:00Z', 'USD');
    refused := pg_temp.refusal($q$SELECT pg_temp.match_credit(16, 16, 1, 'client-032')$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC003 %asks for exactly%' THEN
        RAISE EXCEPTION 'FAILED: money in another currency was matched to a payment (%)', refused;
    END IF;
    RAISE NOTICE 'ok: for exactly the amount asked, in the currency asked';

    -- While the payment still waits for it, if it came in time and the order can still be paid.
    PERFORM pg_temp.received_credit(17, pg_temp.account(17), 10000, '2026-11-24T12:10:00Z');
    refused := pg_temp.refusal($q$SELECT pg_temp.match_credit(17, 17, 1, 'client-032')$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC003 %is not waiting for money%' THEN
        RAISE EXCEPTION 'FAILED: money was matched to a payment that had timed out (%)', refused;
    END IF;
    RAISE NOTICE 'ok: while the payment still waits for it';

    PERFORM pg_temp.received_credit(18, pg_temp.account(18), 10000, '2026-11-24T12:15:00Z');
    refused := pg_temp.refusal($q$SELECT pg_temp.match_credit(18, 18, 1, 'client-032')$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC003 %timed out%' THEN
        RAISE EXCEPTION 'FAILED: money that came as the payment timed out was matched to it (%)', refused;
    END IF;
    PERFORM pg_temp.received_credit(19, pg_temp.account(19), 10000, '2026-11-24T12:14:59Z');
    PERFORM pg_temp.match_credit(19, 19, 1, 'client-032');
    RAISE NOTICE 'ok: if it came before the payment timed out, by the bank''s clock';

    PERFORM pg_temp.received_credit(20, pg_temp.account(20), 10000, '2026-11-24T12:10:00Z');
    refused := pg_temp.refusal($q$SELECT pg_temp.match_credit(20, 20, 2, 'client-032')$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC003 %can no longer be paid%' THEN
        RAISE EXCEPTION 'FAILED: money that came after the order''s deadline was matched to its payment (%)', refused;
    END IF;
    PERFORM pg_temp.received_credit(21, pg_temp.account(21), 10000, '2026-11-24T12:10:00Z');
    refused := pg_temp.refusal($q$SELECT pg_temp.match_credit(21, 21, 3, 'client-032')$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC003 %can no longer be paid%' THEN
        RAISE EXCEPTION 'FAILED: money for a closed order was matched to its payment (%)', refused;
    END IF;
    RAISE NOTICE 'ok: and the order can still be paid';

    -- To the second: money that came at the order's deadline came too late, and money that came a second before it did not (attempt 20 outlives
    -- the order's deadline, 12:05, so that only the order's deadline is in the way).
    PERFORM pg_temp.received_credit(64, pg_temp.account(20), 10000, '2026-11-24T12:05:00Z');
    PERFORM pg_temp.must_refuse_with('money that came at the order''s deadline matched to its payment', 'BC003 %can no longer be paid%',
        $q$SELECT pg_temp.match_credit(64, 20, 2, 'client-032')$q$);
    PERFORM pg_temp.received_credit(65, pg_temp.account(20), 10000, '2026-11-24T12:04:59Z');
    PERFORM pg_temp.must_keep('money that came a second before the order''s deadline matched to its payment',
        $q$SELECT pg_temp.match_credit(65, 20, 2, 'client-032')$q$);
    RAISE NOTICE 'ok: money pays an order only if it came before the order''s deadline, to the second';

    -- The money that fits is matched, and at most one credit pays a payment.
    PERFORM pg_temp.match_credit(1, 1, 1, 'client-032');
    IF (SELECT (status, attempt_id = pg_temp.attempt_id(1), order_id = pg_temp.order_id(1), client_id)::text FROM gateway.bank_credit WHERE credit_id = pg_temp.credit_id(1))
       IS DISTINCT FROM '(MATCHED,t,t,client-032)' THEN
        RAISE EXCEPTION 'FAILED: money that fits the payment was not matched to it';
    END IF;
    RAISE NOTICE 'ok: money that fits is matched to its payment';

    PERFORM pg_temp.received_credit(23, pg_temp.account(1), 10000, '2026-11-24T12:11:00Z');
    refused := pg_temp.refused_by($q$SELECT pg_temp.match_credit(23, 1, 1, 'client-032')$q$);
    IF refused IS DISTINCT FROM 'ux_bank_credit_pays_one_payment' THEN
        RAISE EXCEPTION 'FAILED: a second credit was matched to a payment that one already pays, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: one credit pays a payment';
END $$;

-- What the shape of a credit says about the payment it names --------------------------------------------------------------------------------------

SELECT pg_temp.received_credit(31, pg_temp.account(99), 10000, '2026-11-24T12:10:00Z');
SELECT pg_temp.received_credit(32, pg_temp.account(13), 10000, '2026-11-24T12:10:00Z');

DO $$
DECLARE
    refused TEXT;
BEGIN
    -- The payment's columns come together.
    refused := pg_temp.refused_by($q$
        UPDATE gateway.bank_credit SET status = 'TO_RETURN', return_reason = 'WRONG_AMOUNT', attempt_id = pg_temp.attempt_id(13), updated_at = '2026-11-24T12:12:00Z', row_version = 2
         WHERE credit_id = pg_temp.credit_id(32)$q$);
    IF refused IS DISTINCT FROM 'ck_bank_credit_payment_is_whole' THEN
        RAISE EXCEPTION 'FAILED: a credit named an attempt without its order and merchant, or was refused by the wrong rule (%)', refused;
    END IF;
    -- Its order and its merchant come with it, each of them.
    PERFORM pg_temp.transfer_attempt(73);
    PERFORM pg_temp.received_credit(73, pg_temp.account(73), 10000, '2026-11-24T12:10:00Z');
    PERFORM pg_temp.must_refuse('a credit naming a payment and its order but not its merchant', 'ck_bank_credit_payment_is_whole', $q$
        UPDATE gateway.bank_credit SET status = 'TO_RETURN', return_reason = 'WRONG_AMOUNT', attempt_id = pg_temp.attempt_id(73), order_id = pg_temp.order_id(1),
               updated_at = '2026-11-24T12:12:00Z', row_version = 2
         WHERE credit_id = pg_temp.credit_id(73)$q$);
    PERFORM pg_temp.must_refuse('a credit naming a payment and its merchant but not its order', 'ck_bank_credit_payment_is_whole', $q$
        UPDATE gateway.bank_credit SET status = 'TO_RETURN', return_reason = 'WRONG_AMOUNT', attempt_id = pg_temp.attempt_id(73), client_id = 'client-032',
               updated_at = '2026-11-24T12:12:00Z', row_version = 2
         WHERE credit_id = pg_temp.credit_id(73)$q$);
    RAISE NOTICE 'ok: a credit names a payment with its order and merchant, or none';

    -- A credit that has only been received names no payment, and one that pays names its payment.
    refused := pg_temp.refused_by($q$
        UPDATE gateway.bank_credit SET attempt_id = pg_temp.attempt_id(13), order_id = pg_temp.order_id(1), client_id = 'client-032', updated_at = '2026-11-24T12:12:00Z', row_version = 2
         WHERE credit_id = pg_temp.credit_id(32)$q$);
    IF refused IS DISTINCT FROM 'ck_bank_credit_received_names_no_payment' THEN
        RAISE EXCEPTION 'FAILED: a credit that was only received named a payment, or was refused by the wrong rule (%)', refused;
    END IF;
    refused := pg_temp.refused_by($q$
        UPDATE gateway.bank_credit SET status = 'MATCHED', updated_at = '2026-11-24T12:12:00Z', row_version = 2 WHERE credit_id = pg_temp.credit_id(32)$q$);
    IF refused IS DISTINCT FROM 'ck_bank_credit_paid_names_its_payment' THEN
        RAISE EXCEPTION 'FAILED: a credit was matched to no payment, or was refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: a credit that pays names its payment';

    -- Money that is held says why, and money that is not held does not.
    refused := pg_temp.refused_by($q$
        UPDATE gateway.bank_credit SET status = 'TO_RETURN', updated_at = '2026-11-24T12:12:00Z', row_version = 2 WHERE credit_id = pg_temp.credit_id(31)$q$);
    IF refused IS DISTINCT FROM 'ck_bank_credit_held_has_a_reason' THEN
        RAISE EXCEPTION 'FAILED: money was held without a reason, or refused by the wrong rule (%)', refused;
    END IF;
    refused := pg_temp.refused_by($q$
        UPDATE gateway.bank_credit SET return_reason = 'UNKNOWN_REFERENCE', updated_at = '2026-11-24T12:12:00Z', row_version = 2 WHERE credit_id = pg_temp.credit_id(31)$q$);
    IF refused IS DISTINCT FROM 'ck_bank_credit_held_has_a_reason' THEN
        RAISE EXCEPTION 'FAILED: money not held was given a reason to be sent back, or refused by the wrong rule (%)', refused;
    END IF;
    refused := pg_temp.refused_by($q$
        UPDATE gateway.bank_credit SET status = 'TO_RETURN', return_reason = 'NOT_A_REASON', updated_at = '2026-11-24T12:12:00Z', row_version = 2 WHERE credit_id = pg_temp.credit_id(31)$q$);
    IF refused IS DISTINCT FROM 'bank_credit_return_reason_check' THEN
        RAISE EXCEPTION 'FAILED: money was held for a reason the gateway does not know, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: money that is held says why, for one of the reasons the gateway knows';

    -- Only money sent to an account that is none of ours is unknown, and then it names no payment.
    refused := pg_temp.refused_by($q$
        UPDATE gateway.bank_credit SET status = 'TO_RETURN', return_reason = 'UNKNOWN_REFERENCE', attempt_id = pg_temp.attempt_id(13), order_id = pg_temp.order_id(1),
               client_id = 'client-032', updated_at = '2026-11-24T12:12:00Z', row_version = 2
         WHERE credit_id = pg_temp.credit_id(32)$q$);
    IF refused IS DISTINCT FROM 'ck_bank_credit_unknown_names_no_payment' THEN
        RAISE EXCEPTION 'FAILED: money for a known payment was sent back as unknown, or refused by the wrong rule (%)', refused;
    END IF;
    refused := pg_temp.refused_by($q$
        UPDATE gateway.bank_credit SET status = 'TO_RETURN', return_reason = 'WRONG_AMOUNT', updated_at = '2026-11-24T12:12:00Z', row_version = 2 WHERE credit_id = pg_temp.credit_id(31)$q$);
    IF refused IS DISTINCT FROM 'ck_bank_credit_unknown_names_no_payment' THEN
        RAISE EXCEPTION 'FAILED: money for no payment was sent back for the wrong amount, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: only money sent to an unknown account is sent back as unknown';

    -- Money held for a payment names the bank transfer it was sent to, and no more is asked of it: it may be any amount.
    PERFORM pg_temp.received_credit(33, 'rail12abc', 10000, '2026-11-24T12:10:00Z');
    refused := pg_temp.refusal($q$SELECT pg_temp.hold_credit(33, 'WRONG_AMOUNT', 12)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC003 %is not the bank transfer of account%' THEN
        RAISE EXCEPTION 'FAILED: money was held for a payment that was not a bank transfer (%)', refused;
    END IF;
    PERFORM pg_temp.hold_credit(32, 'WRONG_AMOUNT', 13);
    IF (SELECT (status, return_reason, attempt_id = pg_temp.attempt_id(13))::text FROM gateway.bank_credit WHERE credit_id = pg_temp.credit_id(32))
       IS DISTINCT FROM '(TO_RETURN,WRONG_AMOUNT,t)' THEN
        RAISE EXCEPTION 'FAILED: money for the wrong amount was not held against its payment';
    END IF;
    PERFORM pg_temp.hold_credit(31, 'UNKNOWN_REFERENCE', NULL);
    PERFORM pg_temp.received_credit(34, pg_temp.account(15), 9999.99, '2026-11-24T12:10:00Z');
    PERFORM pg_temp.hold_credit(34, 'WRONG_AMOUNT', 15);
    RAISE NOTICE 'ok: money that pays nothing is held, against the payment it was sent for if there was one';

    -- A credit that pays is applied only to a payment that was taken.
    refused := pg_temp.refusal($q$
        UPDATE gateway.bank_credit SET status = 'APPLIED', updated_at = '2026-11-24T12:13:00Z', row_version = 3 WHERE credit_id = pg_temp.credit_id(1)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC003 %which was not taken%' THEN
        RAISE EXCEPTION 'FAILED: money was applied to a payment that was not taken (%)', refused;
    END IF;
    RAISE NOTICE 'ok: money is applied only to a payment that was taken';
END $$;

-- An approved bank transfer is one that money was matched to ----------------------------------------------------------------------------------

SELECT pg_temp.transfer_attempt(40);
SELECT pg_temp.transfer_attempt(41);
SELECT pg_temp.received_credit(41, pg_temp.account(41), 10000, '2026-11-24T12:10:00Z');
SELECT pg_temp.match_credit(41, 41, 1, 'client-032');

DO $$
DECLARE
    refused TEXT;
BEGIN
    refused := pg_temp.refusal($q$
        UPDATE gateway.payment_attempt SET status = 'AUTHORIZED', updated_at = '2026-11-24T12:12:00Z', row_version = 3 WHERE attempt_id = pg_temp.attempt_id(40)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC004 %' THEN
        RAISE EXCEPTION 'FAILED: a bank transfer was approved with no money matched to it (%)', refused;
    END IF;
    refused := pg_temp.refusal($q$
        UPDATE gateway.payment_attempt SET status = 'AUTHORIZED', updated_at = '2026-11-24T12:12:00Z', row_version = 3 WHERE attempt_id = pg_temp.attempt_id(2)$q$);
    IF refused IS NOT NULL THEN
        RAISE EXCEPTION 'FAILED: a UPI payment was refused its approval by a rule for bank transfers (%)', refused;
    END IF;
    UPDATE gateway.payment_attempt SET status = 'AUTHORIZED', updated_at = '2026-11-24T12:12:00Z', row_version = 3 WHERE attempt_id = pg_temp.attempt_id(41);

    -- Money is applied once the payment is taken, not when it is only approved.
    PERFORM pg_temp.must_refuse_with('money applied to a payment that was only approved', 'BC003 %which was not taken%',
        $q$UPDATE gateway.bank_credit SET status = 'APPLIED', updated_at = '2026-11-24T12:12:30Z', row_version = 3 WHERE credit_id = pg_temp.credit_id(41)$q$);
    RAISE NOTICE 'ok: a bank transfer is approved only for money that was matched to it';

    -- Money that was matched is applied to its payment: the payment does not time out, fail or lapse under it.
    refused := pg_temp.refusal($q$
        UPDATE gateway.payment_attempt SET status = 'EXPIRED', decline_code = 'TIMED_OUT', updated_at = '2026-11-24T12:16:00Z', row_version = 3 WHERE attempt_id = pg_temp.attempt_id(1)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC005 %' THEN
        RAISE EXCEPTION 'FAILED: a payment with money matched to it was timed out (%)', refused;
    END IF;
    refused := pg_temp.refusal($q$
        UPDATE gateway.payment_attempt SET status = 'FAILED', decline_code = 'PROCESSOR_ERROR', updated_at = '2026-11-24T12:16:00Z', row_version = 3 WHERE attempt_id = pg_temp.attempt_id(1)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC005 %' THEN
        RAISE EXCEPTION 'FAILED: a payment with money matched to it was failed (%)', refused;
    END IF;
    refused := pg_temp.refusal($q$
        UPDATE gateway.payment_attempt SET status = 'DECLINED', decline_code = 'SUPERSEDED', updated_at = '2026-11-24T12:16:00Z', row_version = 3 WHERE attempt_id = pg_temp.attempt_id(1)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC005 %' THEN
        RAISE EXCEPTION 'FAILED: a payment with money matched to it was declined (%)', refused;
    END IF;
    refused := pg_temp.refusal($q$
        UPDATE gateway.payment_attempt SET status = 'AUTHENTICATION_FAILED', decline_code = 'TOO_MANY_TRIES', updated_at = '2026-11-24T12:16:00Z', row_version = 3 WHERE attempt_id = pg_temp.attempt_id(1)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC005 %' THEN
        RAISE EXCEPTION 'FAILED: a payment with money matched to it was failed in its authentication (%)', refused;
    END IF;
    refused := pg_temp.refusal($q$
        UPDATE gateway.payment_attempt SET status = 'EXPIRED', decline_code = 'TIMED_OUT', updated_at = '2026-11-24T12:16:00Z', row_version = 3 WHERE attempt_id = pg_temp.attempt_id(40)$q$);
    IF refused IS NOT NULL THEN
        RAISE EXCEPTION 'FAILED: a payment with no money matched to it could not time out (%)', refused;
    END IF;
    RAISE NOTICE 'ok: a payment with money matched to it does not time out, fail or lapse, and one without can';

    -- Applied once the payment is taken.
    UPDATE gateway.payment_attempt SET status = 'AUTHORIZED', updated_at = '2026-11-24T12:12:00Z', row_version = 3 WHERE attempt_id = pg_temp.attempt_id(1);
    UPDATE gateway.payment_attempt SET status = 'CAPTURED', captured_at = '2026-11-24T12:13:00Z', provider_payment_id = 'pay_032_1', updated_at = '2026-11-24T12:13:00Z', row_version = 4
     WHERE attempt_id = pg_temp.attempt_id(1);
    UPDATE gateway.bank_credit SET status = 'APPLIED', updated_at = '2026-11-24T12:13:00Z', row_version = 3 WHERE credit_id = pg_temp.credit_id(1);
    INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.credit_id(1), 3, 'MATCHED', 'APPLIED', '2026-11-24T12:13:00Z', 'APPLIED_TO_PAYMENT');
    RAISE NOTICE 'ok: money is applied to its payment once the payment is taken';
END $$;

-- Money that is held, and the payment it names ----------------------------------------------------------------------------------------------

DO $$
BEGIN
    -- Wrong money held for a payment does not approve it, and does not stand in the way of the right money, however much of it there is.
    PERFORM pg_temp.transfer_attempt(60);
    PERFORM pg_temp.received_credit(60, pg_temp.account(60), 9999, '2026-11-24T12:10:00Z');
    PERFORM pg_temp.hold_credit(60, 'WRONG_AMOUNT', 60);
    PERFORM pg_temp.must_refuse_with('a bank transfer approved for money that was only held', 'BC004 %', $q$
        UPDATE gateway.payment_attempt SET status = 'AUTHORIZED', updated_at = '2026-11-24T12:12:00Z', row_version = 3 WHERE attempt_id = pg_temp.attempt_id(60)$q$);
    PERFORM pg_temp.received_credit(61, pg_temp.account(60), 10001, '2026-11-24T12:10:30Z');
    PERFORM pg_temp.must_keep('a second credit held for the same payment', $q$SELECT pg_temp.hold_credit(61, 'WRONG_AMOUNT', 60)$q$);
    PERFORM pg_temp.received_credit(62, pg_temp.account(60), 10000, '2026-11-24T12:11:00Z');
    PERFORM pg_temp.must_keep('the right money matched to a payment that wrong money was held for', $q$SELECT pg_temp.match_credit(62, 60, 1, 'client-032')$q$);
    RAISE NOTICE 'ok: money held for a payment is not money that pays it';

    -- Nor does it keep the payment from timing out: only money that was matched does.
    PERFORM pg_temp.transfer_attempt(63);
    PERFORM pg_temp.received_credit(63, pg_temp.account(63), 9999, '2026-11-24T12:10:00Z');
    PERFORM pg_temp.hold_credit(63, 'WRONG_AMOUNT', 63);
    PERFORM pg_temp.must_keep('a payment that wrong money was held for timing out', $q$
        UPDATE gateway.payment_attempt SET status = 'EXPIRED', decline_code = 'TIMED_OUT', updated_at = '2026-11-24T12:16:00Z', row_version = 3 WHERE attempt_id = pg_temp.attempt_id(63)$q$);
    RAISE NOTICE 'ok: only money that was matched keeps a payment from timing out';

    -- Money is held for each reason the gateway knows, and the step that says so is kept with it.
    PERFORM pg_temp.transfer_attempt(66);
    PERFORM pg_temp.received_credit(66, pg_temp.account(66), 10000, '2026-11-24T12:10:00Z');
    PERFORM pg_temp.must_keep('money held because it came late or for a closed order', $q$SELECT pg_temp.hold_credit(66, 'LATE_OR_CLOSED', 66)$q$);
    PERFORM pg_temp.transfer_attempt(67);
    PERFORM pg_temp.received_credit(67, pg_temp.account(67), 10000, '2026-11-24T12:10:00Z');
    PERFORM pg_temp.must_keep('money held because the payment was paid already', $q$SELECT pg_temp.hold_credit(67, 'ALREADY_PAID', 67)$q$);
    PERFORM pg_temp.transfer_attempt(68);
    PERFORM pg_temp.received_credit(68, pg_temp.account(68), 10000, '2026-11-24T12:10:00Z');
    PERFORM pg_temp.must_keep('money held because the order was closed', $q$SELECT pg_temp.hold_credit(68, 'ORDER_CLOSED', 68)$q$);
    RAISE NOTICE 'ok: money is held for each of the five reasons, with its step';

    -- Money is applied to a payment that was taken, even one the merchant has refunded in the meantime.
    PERFORM pg_temp.attempt_of(70, 4, 'BANK_TRANSFER', 'Bank transfer', pg_temp.account(70), 'BANK_TRANSFER', '2026-11-24T12:15:00Z');
    PERFORM pg_temp.received_credit(70, pg_temp.account(70), 10000, '2026-11-24T12:10:00Z');
    PERFORM pg_temp.match_credit(70, 70, 4, 'client-032');
    UPDATE gateway.payment_attempt SET status = 'AUTHORIZED', updated_at = '2026-11-24T12:12:00Z', row_version = 3 WHERE attempt_id = pg_temp.attempt_id(70);
    UPDATE gateway.payment_attempt SET status = 'CAPTURED', captured_at = '2026-11-24T12:13:00Z', provider_payment_id = 'pay_032_70', updated_at = '2026-11-24T12:13:00Z', row_version = 4
     WHERE attempt_id = pg_temp.attempt_id(70);
    UPDATE gateway.payment_attempt SET status = 'REFUNDED', refund_id = 'gp_rfd_032_70', refunded_at = '2026-11-24T12:14:00Z', updated_at = '2026-11-24T12:14:00Z', row_version = 5
     WHERE attempt_id = pg_temp.attempt_id(70);
    PERFORM pg_temp.must_keep('money applied to a payment the merchant has refunded', $q$SELECT pg_temp.apply_credit(70)$q$);
    RAISE NOTICE 'ok: money is applied to a payment that was taken, one refunded since included';
END $$;

-- Sending money back -----------------------------------------------------------------------------------------------------------------------------------

DO $$
DECLARE
    refused TEXT;
BEGIN
    refused := pg_temp.refused_by($q$
        UPDATE gateway.bank_credit SET status = 'RETURNED', returned_at = '2026-11-24T12:20:00Z', updated_at = '2026-11-24T12:20:00Z', row_version = 3
         WHERE credit_id = pg_temp.credit_id(31)$q$);
    IF refused IS DISTINCT FROM 'ck_bank_credit_return_pair' THEN
        RAISE EXCEPTION 'FAILED: money was sent back at a time with no bank reference, or refused by the wrong rule (%)', refused;
    END IF;
    refused := pg_temp.refused_by($q$
        UPDATE gateway.bank_credit SET status = 'RETURNED', updated_at = '2026-11-24T12:20:00Z', row_version = 3 WHERE credit_id = pg_temp.credit_id(31)$q$);
    IF refused IS DISTINCT FROM 'ck_bank_credit_returned' THEN
        RAISE EXCEPTION 'FAILED: money was marked as sent back with no bank reference, or refused by the wrong rule (%)', refused;
    END IF;
    refused := pg_temp.refused_by($q$
        UPDATE gateway.bank_credit SET return_reference = 'RET-31', returned_at = '2026-11-24T12:20:00Z', updated_at = '2026-11-24T12:20:00Z', row_version = 3
         WHERE credit_id = pg_temp.credit_id(31)$q$);
    IF refused IS DISTINCT FROM 'ck_bank_credit_returned' THEN
        RAISE EXCEPTION 'FAILED: money still held was given the bank''s reference for money sent back, or refused by the wrong rule (%)', refused;
    END IF;
    refused := pg_temp.refused_by($q$
        UPDATE gateway.bank_credit SET status = 'RETURNED', return_reference = 'not a reference!', returned_at = '2026-11-24T12:20:00Z', updated_at = '2026-11-24T12:20:00Z', row_version = 3
         WHERE credit_id = pg_temp.credit_id(31)$q$);
    IF refused IS DISTINCT FROM 'bank_credit_return_reference_check' THEN
        RAISE EXCEPTION 'FAILED: money was sent back under a reference of the wrong shape, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: money sent back has the bank''s reference and the time it went';

    PERFORM pg_temp.return_credit(31, 'RET-31');
    PERFORM pg_temp.return_credit(32, 'RET-32');
    refused := pg_temp.refused_by($q$SELECT pg_temp.return_credit(34, 'RET-31')$q$);
    IF refused IS DISTINCT FROM 'bank_credit_return_reference_key' THEN
        RAISE EXCEPTION 'FAILED: one bank reference was used for two returns, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: a bank reference for money sent back is used once';

    -- Once set, what a credit names, why it is sent back and how it was sent back stay.
    refused := pg_temp.refusal($q$UPDATE gateway.bank_credit SET return_reference = 'RET-OTHER', updated_at = '2026-11-24T12:21:00Z', row_version = 4 WHERE credit_id = pg_temp.credit_id(31)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC002 %' THEN
        RAISE EXCEPTION 'FAILED: the bank''s reference for money sent back was changed (%)', refused;
    END IF;
    refused := pg_temp.refusal($q$UPDATE gateway.bank_credit SET returned_at = '2026-11-24T12:25:00Z', updated_at = '2026-11-24T12:21:00Z', row_version = 4 WHERE credit_id = pg_temp.credit_id(31)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC002 %' THEN
        RAISE EXCEPTION 'FAILED: the time money was sent back was changed (%)', refused;
    END IF;
    refused := pg_temp.refusal($q$UPDATE gateway.bank_credit SET return_reason = 'LATE_OR_CLOSED', updated_at = '2026-11-24T12:21:00Z', row_version = 4 WHERE credit_id = pg_temp.credit_id(32)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC002 %' THEN
        RAISE EXCEPTION 'FAILED: the reason money was sent back was changed (%)', refused;
    END IF;
    refused := pg_temp.refusal($q$UPDATE gateway.bank_credit SET attempt_id = pg_temp.attempt_id(14), updated_at = '2026-11-24T12:21:00Z', row_version = 4 WHERE credit_id = pg_temp.credit_id(32)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC002 %' THEN
        RAISE EXCEPTION 'FAILED: the payment a credit named was changed (%)', refused;
    END IF;
    refused := pg_temp.refusal($q$UPDATE gateway.bank_credit SET client_id = 'client-033', updated_at = '2026-11-24T12:21:00Z', row_version = 4 WHERE credit_id = pg_temp.credit_id(32)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC002 %' THEN
        RAISE EXCEPTION 'FAILED: the merchant a credit named was changed (%)', refused;
    END IF;
    refused := pg_temp.refusal($q$UPDATE gateway.bank_credit SET order_id = pg_temp.order_id(2), updated_at = '2026-11-24T12:21:00Z', row_version = 4 WHERE credit_id = pg_temp.credit_id(32)$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC002 %' THEN
        RAISE EXCEPTION 'FAILED: the order a credit named was changed (%)', refused;
    END IF;
    RAISE NOTICE 'ok: once set, what a credit names and why and how it was sent back never change';
END $$;

DO $$
BEGIN
    -- The bank's reference for money sent back comes with the time it went, and is up to 64 characters. (Credit 34 is held and not yet sent back.)
    PERFORM pg_temp.must_refuse('money sent back under a reference but at no time', 'ck_bank_credit_return_pair', $q$
        UPDATE gateway.bank_credit SET status = 'RETURNED', return_reference = 'RET-34', updated_at = '2026-11-24T12:20:00Z', row_version = 3
         WHERE credit_id = pg_temp.credit_id(34)$q$);
    PERFORM pg_temp.must_refuse('a bank reference of 65 characters', 'bank_credit_return_reference_check', $q$
        UPDATE gateway.bank_credit SET status = 'RETURNED', return_reference = repeat('R', 65), returned_at = '2026-11-24T12:20:00Z',
               updated_at = '2026-11-24T12:20:00Z', row_version = 3
         WHERE credit_id = pg_temp.credit_id(34)$q$);
    PERFORM pg_temp.received_credit(72, pg_temp.account(72), 10000, '2026-11-24T12:10:00Z');
    PERFORM pg_temp.hold_credit(72, 'UNKNOWN_REFERENCE', NULL);
    PERFORM pg_temp.must_keep('a bank reference of 64 characters', $q$SELECT pg_temp.return_credit(72, repeat('R', 64))$q$);
    RAISE NOTICE 'ok: money sent back has a bank reference of up to 64 characters, and the time it went';

    -- Money that was applied names the payment it was applied to.
    PERFORM pg_temp.received_credit(71, pg_temp.account(71), 10000, '2026-11-24T12:10:00Z');
    PERFORM pg_temp.must_refuse('money applied to no payment', 'ck_bank_credit_paid_names_its_payment', $q$
        UPDATE gateway.bank_credit SET status = 'APPLIED', updated_at = '2026-11-24T12:13:00Z', row_version = 2 WHERE credit_id = pg_temp.credit_id(71)$q$);
    RAISE NOTICE 'ok: money that was applied names the payment it was applied to';
END $$;

-- The history of a credit -------------------------------------------------------------------------------------------------------------------------------

DO $$
DECLARE
    refused TEXT;
BEGIN
    -- It begins with the credit being received.
    PERFORM pg_temp.received_credit(50, pg_temp.account(50), 10000, '2026-11-24T12:10:00Z');
    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(50), 1, 'RECEIVED', 'RECEIVED', now(), 'CREDIT_RECEIVED')$q$);
    IF refused IS DISTINCT FROM 'ck_bank_credit_event_first' THEN
        RAISE EXCEPTION 'FAILED: a history began from a step, or refused by the wrong rule (%)', refused;
    END IF;
    INSERT INTO gateway.bank_credit (credit_id, bank_credit_id, account_number, amount_asset_key, amount, network, received_at, status, created_at, updated_at, row_version)
    VALUES (pg_temp.credit_id(51), 'BANK-51', pg_temp.account(51), 'INR', 10000, 'IMPS', '2026-11-24T12:10:00Z', 'RECEIVED', '2026-11-24T12:10:05Z', '2026-11-24T12:10:05Z', 1);
    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(51), 1, NULL, 'MATCHED', now(), 'MATCHED_TO_PAYMENT')$q$);
    IF refused IS DISTINCT FROM 'ck_bank_credit_event_first' THEN
        RAISE EXCEPTION 'FAILED: a history began with a credit already matched, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: a credit''s history begins with its being received';

    -- Each step gives the reason that belongs to it, and is one the credit may take.
    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(50), 2, 'RECEIVED', 'MATCHED', now(), 'WRONG_AMOUNT')$q$);
    IF refused IS DISTINCT FROM 'ck_bank_credit_event_reason' THEN
        RAISE EXCEPTION 'FAILED: a step was given the reason of another, or refused by the wrong rule (%)', refused;
    END IF;
    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(50), 2, 'RECEIVED', 'TO_RETURN', now(), 'MATCHED_TO_PAYMENT')$q$);
    IF refused IS DISTINCT FROM 'ck_bank_credit_event_reason' THEN
        RAISE EXCEPTION 'FAILED: money was held for no reason of the gateway''s, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: each step gives the reason that belongs to it';

    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(50), 2, 'RECEIVED', 'APPLIED', now(), 'APPLIED_TO_PAYMENT')$q$);
    IF refused IS DISTINCT FROM 'fk_bank_credit_event_transition' THEN
        RAISE EXCEPTION 'FAILED: a credit went from received to applied, or refused by the wrong rule (%)', refused;
    END IF;
    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(31), 4, 'RETURNED', 'TO_RETURN', now(), 'WRONG_AMOUNT')$q$);
    IF refused IS DISTINCT FROM 'fk_bank_credit_event_transition' THEN
        RAISE EXCEPTION 'FAILED: a credit went back from returned, or refused by the wrong rule (%)', refused;
    END IF;
    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(1), 4, 'APPLIED', 'RETURNED', now(), 'RETURNED_TO_SENDER')$q$);
    IF refused IS DISTINCT FROM 'fk_bank_credit_event_transition' THEN
        RAISE EXCEPTION 'FAILED: money paid to a payment was sent back, or refused by the wrong rule (%)', refused;
    END IF;
    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(41), 3, 'MATCHED', 'TO_RETURN', now(), 'WRONG_AMOUNT')$q$);
    IF refused IS DISTINCT FROM 'fk_bank_credit_event_transition' THEN
        RAISE EXCEPTION 'FAILED: money matched to a payment was held, or refused by the wrong rule (%)', refused;
    END IF;
    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(34), 3, 'TO_RETURN', 'MATCHED', now(), 'MATCHED_TO_PAYMENT')$q$);
    IF refused IS DISTINCT FROM 'fk_bank_credit_event_transition' THEN
        RAISE EXCEPTION 'FAILED: money held to be sent back was matched to a payment, or refused by the wrong rule (%)', refused;
    END IF;
    refused := pg_temp.refused_by($q$
        INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(50), 2, 'RECEIVED', 'RETURNED', now(), 'RETURNED_TO_SENDER')$q$);
    IF refused IS DISTINCT FROM 'fk_bank_credit_event_transition' THEN
        RAISE EXCEPTION 'FAILED: money was sent back without being held first, or refused by the wrong rule (%)', refused;
    END IF;
    RAISE NOTICE 'ok: money is decided once: it pays a payment, or it is sent back';

    -- Each step continues from the one before it.
    refused := pg_temp.refusal($q$
        INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(50), 3, 'RECEIVED', 'MATCHED', now(), 'MATCHED_TO_PAYMENT')$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC001 %' THEN
        RAISE EXCEPTION 'FAILED: a step was recorded with one missing before it (%)', refused;
    END IF;
    refused := pg_temp.refusal($q$
        INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(50), 2, 'MATCHED', 'APPLIED', now(), 'APPLIED_TO_PAYMENT')$q$);
    IF refused IS NULL OR refused NOT LIKE 'BC001 %' THEN
        RAISE EXCEPTION 'FAILED: a step was recorded from a status the credit was not in (%)', refused;
    END IF;
    refused := pg_temp.refusal($q$
        INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(50), 1, NULL, 'RECEIVED', now(), 'CREDIT_RECEIVED')$q$);
    IF refused IS NULL OR refused NOT LIKE '23505 %' THEN
        RAISE EXCEPTION 'FAILED: a step was recorded twice (%)', refused;
    END IF;
    RAISE NOTICE 'ok: each step continues from the one before it';
END $$;

-- What each step of a history may be, shape by shape ------------------------------------------------------------------------------------------

DO $$
BEGIN
    -- A credit that has no history yet: nothing comes before its first step, and that is its being received, for no other reason.
    INSERT INTO gateway.bank_credit (credit_id, bank_credit_id, account_number, amount_asset_key, amount, network, received_at, status, created_at, updated_at, row_version)
    VALUES (pg_temp.credit_id(52), 'BANK-52', pg_temp.account(52), 'INR', 10000, 'IMPS', '2026-11-24T12:10:00Z', 'RECEIVED', '2026-11-24T12:10:05Z', '2026-11-24T12:10:05Z', 1);
    PERFORM pg_temp.must_refuse_with('a step recorded for a credit with no step before it', 'BC001 %', $q$
        INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(52), 2, 'RECEIVED', 'MATCHED', now(), 'MATCHED_TO_PAYMENT')$q$);
    PERFORM pg_temp.must_refuse('a first step for another reason than the credit being received', 'ck_bank_credit_event_reason', $q$
        INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(52), 1, NULL, 'RECEIVED', now(), 'WRONG_AMOUNT')$q$);
    INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.credit_id(52), 1, NULL, 'RECEIVED', '2026-11-24T12:10:05Z', 'CREDIT_RECEIVED');
    RAISE NOTICE 'ok: nothing comes before the first step, and it is the credit being received';

    -- Every step gives the reason that belongs to it, and only the first comes from nothing.
    PERFORM pg_temp.must_refuse('a step sending money back, for the reason of another step', 'ck_bank_credit_event_reason', $q$
        INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(34), 3, 'TO_RETURN', 'RETURNED', now(), 'WRONG_AMOUNT')$q$);
    PERFORM pg_temp.must_refuse('a step applying money, for the reason of another step', 'ck_bank_credit_event_reason', $q$
        INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(41), 3, 'MATCHED', 'APPLIED', now(), 'WRONG_AMOUNT')$q$);
    PERFORM pg_temp.must_refuse('a later step that comes from nothing', 'ck_bank_credit_event_first', $q$
        INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(50), 2, NULL, 'MATCHED', now(), 'MATCHED_TO_PAYMENT')$q$);
    RAISE NOTICE 'ok: every step gives the reason that belongs to it, and only the first comes from nothing';

    -- The tables' own checks, with the guards of the history out of the way (a copy with the checks and nothing else): a step is numbered from
    -- 1, and a credit is versioned from 1.
    CREATE TEMP TABLE probe_event (LIKE gateway.bank_credit_event INCLUDING CONSTRAINTS);
    CREATE TEMP TABLE probe_credit (LIKE gateway.bank_credit INCLUDING CONSTRAINTS);
    PERFORM pg_temp.must_refuse('a step numbered zero', 'bank_credit_event_sequence_check', $q$
        INSERT INTO pg_temp.probe_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(50), 0, 'RECEIVED', 'MATCHED', now(), 'MATCHED_TO_PAYMENT')$q$);
    PERFORM pg_temp.must_refuse('a credit at version zero', 'bank_credit_row_version_check', $q$
        INSERT INTO pg_temp.probe_credit (credit_id, bank_credit_id, account_number, amount_asset_key, amount, network, received_at, status, created_at, updated_at, row_version)
        VALUES (pg_temp.credit_id(53), 'BANK-53', pg_temp.account(53), 'INR', 10000, 'IMPS', now(), 'RECEIVED', now(), now(), 0)$q$);
    RAISE NOTICE 'ok: a step is numbered from 1 and a credit is versioned from 1, by the tables'' own checks';
END $$;

-- At commit, a credit is where its history ends -----------------------------------------------------------------------------------------------

DO $$
DECLARE
    refused TEXT;
BEGIN
    BEGIN
        SET CONSTRAINTS gateway.bank_credit_matches_history IMMEDIATE;
        RAISE EXCEPTION 'FAILED: a credit was kept without any history';
    EXCEPTION WHEN SQLSTATE 'BC001' THEN
        RAISE NOTICE 'ok: a credit is never kept without its history';
    END;
    SET CONSTRAINTS gateway.bank_credit_matches_history DEFERRED;

    -- The credit with no history above (51) is given its first step, and the rest is consistent.
    INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.credit_id(51), 1, NULL, 'RECEIVED', '2026-11-24T12:10:05Z', 'CREDIT_RECEIVED');
    SET CONSTRAINTS gateway.bank_credit_matches_history, gateway.bank_credit_event_matches_history IMMEDIATE;
    SET CONSTRAINTS gateway.bank_credit_matches_history, gateway.bank_credit_event_matches_history DEFERRED;

    -- A credit moved without its step is caught, and a step recorded without the credit moving.
    BEGIN
        UPDATE gateway.bank_credit SET status = 'TO_RETURN', return_reason = 'UNKNOWN_REFERENCE', updated_at = '2026-11-24T12:12:00Z', row_version = 2
         WHERE credit_id = pg_temp.credit_id(51);
        SET CONSTRAINTS gateway.bank_credit_matches_history IMMEDIATE;
        RAISE EXCEPTION 'FAILED: a credit was held with no step to say so';
    EXCEPTION WHEN SQLSTATE 'BC001' THEN
        RAISE NOTICE 'ok: a credit never moves without its step';
    END;
    SET CONSTRAINTS gateway.bank_credit_matches_history DEFERRED;

    BEGIN
        INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(51), 2, 'RECEIVED', 'TO_RETURN', '2026-11-24T12:12:00Z', 'UNKNOWN_REFERENCE');
        SET CONSTRAINTS gateway.bank_credit_event_matches_history IMMEDIATE;
        RAISE EXCEPTION 'FAILED: a step was recorded without the credit moving';
    EXCEPTION WHEN SQLSTATE 'BC001' THEN
        RAISE NOTICE 'ok: nor does a step stand without the credit moving';
    END;
    SET CONSTRAINTS gateway.bank_credit_event_matches_history DEFERRED;

    -- The reason money is sent back is the reason of the step that held it.
    BEGIN
        UPDATE gateway.bank_credit SET status = 'TO_RETURN', return_reason = 'WRONG_AMOUNT', attempt_id = pg_temp.attempt_id(14), order_id = pg_temp.order_id(1),
               client_id = 'client-032', updated_at = '2026-11-24T12:12:00Z', row_version = 2
         WHERE credit_id = pg_temp.credit_id(14);
        INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(14), 2, 'RECEIVED', 'TO_RETURN', '2026-11-24T12:12:00Z', 'LATE_OR_CLOSED');
        SET CONSTRAINTS gateway.bank_credit_matches_history IMMEDIATE;
        RAISE EXCEPTION 'FAILED: money was sent back for a reason other than the one its history gives';
    EXCEPTION WHEN SQLSTATE 'BC001' THEN
        RAISE NOTICE 'ok: money is sent back for the reason its history gives';
    END;
    SET CONSTRAINTS gateway.bank_credit_matches_history DEFERRED;

    -- Credits and their history are evidence: never deleted, truncated or rewritten. (A table with checks still to run cannot be truncated, so run them.)
    SET CONSTRAINTS gateway.bank_credit_matches_history, gateway.bank_credit_event_matches_history IMMEDIATE;
    SET CONSTRAINTS gateway.bank_credit_matches_history, gateway.bank_credit_event_matches_history DEFERRED;

    -- The check at commit stands by itself. With the table's own rule that only held money names a reason set aside (it comes back when the block
    -- ends), money that names none while its history says why it was held is still caught, and so is money that names a reason its history does not give.
    PERFORM pg_temp.received_credit(74, pg_temp.account(74), 10000, '2026-11-24T12:10:00Z');
    PERFORM pg_temp.received_credit(75, pg_temp.account(75), 10000, '2026-11-24T12:10:00Z');
    SET CONSTRAINTS gateway.bank_credit_matches_history, gateway.bank_credit_event_matches_history IMMEDIATE;
    SET CONSTRAINTS gateway.bank_credit_matches_history, gateway.bank_credit_event_matches_history DEFERRED;
    BEGIN
        ALTER TABLE gateway.bank_credit DROP CONSTRAINT ck_bank_credit_held_has_a_reason;
        UPDATE gateway.bank_credit SET status = 'TO_RETURN', updated_at = '2026-11-24T12:12:00Z', row_version = 2
         WHERE credit_id = pg_temp.credit_id(74);
        INSERT INTO gateway.bank_credit_event (credit_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.credit_id(74), 2, 'RECEIVED', 'TO_RETURN', '2026-11-24T12:12:00Z', 'UNKNOWN_REFERENCE');
        SET CONSTRAINTS gateway.bank_credit_matches_history IMMEDIATE;
        RAISE EXCEPTION 'FAILED: money was kept as held with no reason, though its history gives one';
    EXCEPTION WHEN SQLSTATE 'BC001' THEN
        RAISE NOTICE 'ok: money is never held with no reason when its history gives one';
    END;
    SET CONSTRAINTS gateway.bank_credit_matches_history DEFERRED;
    BEGIN
        ALTER TABLE gateway.bank_credit DROP CONSTRAINT ck_bank_credit_held_has_a_reason;
        UPDATE gateway.bank_credit SET return_reason = 'UNKNOWN_REFERENCE', updated_at = '2026-11-24T12:12:00Z', row_version = 2
         WHERE credit_id = pg_temp.credit_id(75);
        SET CONSTRAINTS gateway.bank_credit_matches_history IMMEDIATE;
        RAISE EXCEPTION 'FAILED: money was kept with a reason to be sent back that its history does not give';
    EXCEPTION WHEN SQLSTATE 'BC001' THEN
        RAISE NOTICE 'ok: money names no reason to be sent back that its history does not give';
    END;
    SET CONSTRAINTS gateway.bank_credit_matches_history DEFERRED;

    BEGIN
        DELETE FROM gateway.bank_credit WHERE credit_id = pg_temp.credit_id(31);
        RAISE EXCEPTION 'FAILED: a credit was deleted';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        NULL;
    END;
    BEGIN
        TRUNCATE gateway.bank_credit_event;
        RAISE EXCEPTION 'FAILED: the history of credits was truncated';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        NULL;
    END;
    BEGIN
        -- With the history's own guard set aside (until this block is undone), the credits' guard alone stands in the way.
        ALTER TABLE gateway.bank_credit_event DISABLE TRIGGER bank_credit_event_no_truncate;
        TRUNCATE gateway.bank_credit CASCADE;
        RAISE EXCEPTION 'FAILED: the credits were truncated';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        NULL;
    END;
    BEGIN
        UPDATE gateway.bank_credit_event SET reason = 'UNKNOWN_REFERENCE' WHERE credit_id = pg_temp.credit_id(31) AND sequence = 1;
        RAISE EXCEPTION 'FAILED: a step of a credit''s history was rewritten';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        NULL;
    END;
    BEGIN
        DELETE FROM gateway.bank_credit_event WHERE credit_id = pg_temp.credit_id(31) AND sequence = 1;
        RAISE EXCEPTION 'FAILED: a step of a credit''s history was deleted';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        RAISE NOTICE 'ok: credits and their history are never deleted, truncated or rewritten';
    END;
END $$;

-- Money that pays nothing in the books ---------------------------------------------------------------------------------------------------------

DO $$
DECLARE
    refused TEXT;
BEGIN
    -- An entry of money held, and one of money sent back, belong to the credit.
    WITH entry AS (
        INSERT INTO ledger.journal_entry (entry_id, kind, order_id, posted_at)
        VALUES ('c0320000-0000-0000-0000-000000000001', 'BANK_CREDIT_HELD', pg_temp.credit_id(31), '2026-11-24T12:12:00Z')
        RETURNING entry_id
    )
    INSERT INTO ledger.journal_line (entry_id, line_number, account_code, asset_key, side, amount)
    SELECT entry_id, line_number, account_code, asset_key, side, amount
      FROM entry,
           (VALUES (1, 'assets:psp_clearing:gateway-processor', 'INR', 'DEBIT', 10000::numeric),
                   (2, 'liabilities:unmatched_bank_credits', 'INR', 'CREDIT', 10000)) AS lines (line_number, account_code, asset_key, side, amount);
    WITH entry AS (
        INSERT INTO ledger.journal_entry (entry_id, kind, order_id, posted_at)
        VALUES ('c0320000-0000-0000-0000-000000000002', 'BANK_CREDIT_RETURNED', pg_temp.credit_id(31), '2026-11-24T12:20:00Z')
        RETURNING entry_id
    )
    INSERT INTO ledger.journal_line (entry_id, line_number, account_code, asset_key, side, amount)
    SELECT entry_id, line_number, account_code, asset_key, side, amount
      FROM entry,
           (VALUES (1, 'liabilities:unmatched_bank_credits', 'INR', 'DEBIT', 10000::numeric),
                   (2, 'assets:psp_clearing:gateway-processor', 'INR', 'CREDIT', 10000)) AS lines (line_number, account_code, asset_key, side, amount);
    SET CONSTRAINTS ledger.journal_entry_subject_exists IMMEDIATE;
    SET CONSTRAINTS ledger.journal_entry_subject_exists DEFERRED;
    RAISE NOTICE 'ok: the books of money held, and of money sent back, belong to the credit';

    -- An entry whose subject is none of an order, a crypto payment or a credit is still refused.
    BEGIN
        WITH entry AS (
            INSERT INTO ledger.journal_entry (entry_id, kind, order_id, posted_at)
            VALUES ('c0320000-0000-0000-0000-000000000003', 'BANK_CREDIT_HELD', 'c0320000-0000-0000-0000-0000000000ff', '2026-11-24T12:12:00Z')
            RETURNING entry_id
        )
        INSERT INTO ledger.journal_line (entry_id, line_number, account_code, asset_key, side, amount)
        SELECT entry_id, line_number, account_code, asset_key, side, amount
          FROM entry,
               (VALUES (1, 'assets:psp_clearing:gateway-processor', 'INR', 'DEBIT', 10000::numeric),
                       (2, 'liabilities:unmatched_bank_credits', 'INR', 'CREDIT', 10000)) AS lines (line_number, account_code, asset_key, side, amount);
        SET CONSTRAINTS ledger.journal_entry_subject_exists IMMEDIATE;
        RAISE EXCEPTION 'FAILED: a journal entry for something that is no order, payment or credit was accepted';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: an entry whose subject is none of an order, a crypto payment or a credit is refused';
    END;
    SET CONSTRAINTS ledger.journal_entry_subject_exists DEFERRED;
END $$;

-- The books of an order, and of a payment in crypto, are still accepted ----------------------------------------------------------------------

DO $$
BEGIN
    -- An entry of an order's own.
    WITH entry AS (
        INSERT INTO ledger.journal_entry (entry_id, kind, order_id, posted_at)
        VALUES ('c0320000-0000-0000-0000-000000000004', 'FIAT_RECEIVED', pg_temp.order_id(1), '2026-11-24T12:13:00Z')
        RETURNING entry_id
    )
    INSERT INTO ledger.journal_line (entry_id, line_number, account_code, asset_key, side, amount)
    SELECT entry_id, line_number, account_code, asset_key, side, amount
      FROM entry,
           (VALUES (1, 'assets:psp_clearing:gateway-processor', 'INR', 'DEBIT', 10000::numeric),
                   (2, 'liabilities:unmatched_bank_credits', 'INR', 'CREDIT', 10000)) AS lines (line_number, account_code, asset_key, side, amount);
    BEGIN
        SET CONSTRAINTS ledger.journal_entry_subject_exists IMMEDIATE;
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE EXCEPTION 'FAILED: the books of an order were refused';
    END;
    SET CONSTRAINTS ledger.journal_entry_subject_exists DEFERRED;
    RAISE NOTICE 'ok: an entry of an order''s own is still accepted';

    -- An entry of a payment in crypto.
    INSERT INTO gateway.crypto_payment (
        payment_id, client_id, customer_id, merchant_address, status,
        price_asset_key, price_amount, pay_asset_key, pay_amount, market_rate,
        settlement_kind, service_fee, gst_amount, network_fee, settlement_amount, pivot_amount, pivot_asset_key,
        price_path, pricing_policy_version, quote_created_at, pay_by, created_at, updated_at)
    VALUES (
        'a1800000-0000-0000-0000-000000000032', 'client-032', 'cust_verified', '0x1111111111111111111111111111111111111111', 'AWAITING_DEPOSIT',
        'INR', 10000, 'USDC@ethereum', 118, 0.0118,
        'STABLECOIN', 1.77, 0.3186, 1.5, 114.4114, 118, 'USD',
        '[]', 'test', '2026-12-01T10:00:00Z', '2026-12-01T10:30:00Z', '2026-12-01T10:00:00Z', '2026-12-01T10:00:00Z');
    WITH entry AS (
        INSERT INTO ledger.journal_entry (entry_id, kind, order_id, posted_at)
        VALUES ('c0320000-0000-0000-0000-000000000005', 'CRYPTO_RECEIVED', 'a1800000-0000-0000-0000-000000000032', '2026-12-01T10:05:00Z')
        RETURNING entry_id
    )
    INSERT INTO ledger.journal_line (entry_id, line_number, account_code, asset_key, side, amount)
    SELECT entry_id, line_number, account_code, asset_key, side, amount
      FROM entry,
           (VALUES (1, 'assets:psp_clearing:gateway-processor', 'INR', 'DEBIT', 10000::numeric),
                   (2, 'liabilities:unmatched_bank_credits', 'INR', 'CREDIT', 10000)) AS lines (line_number, account_code, asset_key, side, amount);
    BEGIN
        SET CONSTRAINTS ledger.journal_entry_subject_exists IMMEDIATE;
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE EXCEPTION 'FAILED: the books of a payment in crypto were refused';
    END;
    SET CONSTRAINTS ledger.journal_entry_subject_exists DEFERRED;
    RAISE NOTICE 'ok: an entry of a payment in crypto is still accepted';
END $$;

ROLLBACK;
