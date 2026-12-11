-- Constraint tests for 025_card_disputes. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/025_card_dispute_constraints.sql

BEGIN;

INSERT INTO gateway.asset (asset_key, kind, code, network, scale, network_fee_asset_key, name) VALUES
    ('INR', 'FIAT', 'INR', NULL, 2, NULL, 'Indian Rupee'),
    ('USD', 'FIAT', 'USD', NULL, 2, NULL, 'US Dollar'),
    ('ETH@ethereum', 'CRYPTO', 'ETH', 'ethereum', 18, 'ETH@ethereum', 'Ether'),
    ('USDC@ethereum', 'CRYPTO', 'USDC', 'ethereum', 6, 'ETH@ethereum', 'USD Coin on Ethereum')
ON CONFLICT (asset_key) DO NOTHING;
INSERT INTO gateway.api_client (client_id, display_name, key_sha256) VALUES
    ('client-025', 'Test client', repeat('6', 64)),
    ('client-025b', 'Other test client', repeat('7', 64));

CREATE FUNCTION pg_temp.order_id(n INT) RETURNS UUID LANGUAGE sql AS $$
    SELECT ('80000000-0000-0000-0025-' || lpad(n::text, 12, '0'))::uuid;
$$;

CREATE FUNCTION pg_temp.attempt_id(n INT) RETURNS UUID LANGUAGE sql AS $$
    SELECT ('a0000000-0000-0000-0025-' || lpad(n::text, 12, '0'))::uuid;
$$;

CREATE FUNCTION pg_temp.dispute_id(n INT) RETURNS UUID LANGUAGE sql AS $$
    SELECT ('d0000000-0000-0000-0025-' || lpad(n::text, 12, '0'))::uuid;
$$;

-- Order n of client-025, in the given status, with one payment of 10,000 INR (attempt n) by the given method, in the given status.
CREATE FUNCTION pg_temp.paid_order(n INT, order_status TEXT, attempt_status TEXT DEFAULT 'CAPTURED', method TEXT DEFAULT 'CARD')
RETURNS UUID LANGUAGE plpgsql AS $$
DECLARE
    quote_id UUID := ('70000000-0000-0000-0025-' || lpad(n::text, 12, '0'))::uuid;
    order_id UUID := pg_temp.order_id(n);
    attempt_id UUID := pg_temp.attempt_id(n);
    taken BOOLEAN := attempt_status IN ('CAPTURED', 'REFUNDED');
    card BOOLEAN := method = 'CARD';
BEGIN
    INSERT INTO gateway.quote (
        quote_id, client_id, source_asset_key, source_amount, service_fee, net_source_amount,
        destination_asset_key, gross_destination_amount, network_fee, destination_amount,
        market_rate, customer_rate, pivot_asset_key, pivot_amount, price_path, pricing_policy_version, created_at, expires_at)
    VALUES (quote_id, 'client-025', 'INR', 10000, 150, 9850, 'USDC@ethereum', 115.64885, 1.5, 114.14885, 0.0118, 0.011741, 'USD', 118,
            '[]', 'test', '2026-11-24T12:00:00Z', '2026-11-24T12:01:00Z');
    INSERT INTO gateway.payment_order (
        order_id, client_id, customer_id, quote_id, destination_address, status, payment_deadline, created_at, updated_at)
    VALUES (order_id, 'client-025', 'cust_verified', quote_id, '0x1111111111111111111111111111111111111111', order_status,
            '2026-11-24T12:15:00Z', '2026-11-24T12:00:30Z', '2026-11-24T12:30:00Z');
    INSERT INTO gateway.payment_attempt (
        attempt_id, order_id, client_id, method, amount_asset_key, amount, status, instrument_label, instrument_brand, instrument_last4,
        rail_reference, created_at, updated_at, expires_at, captured_at, provider_payment_id, refund_id, refunded_at, row_version)
    VALUES (attempt_id, order_id, 'client-025', method, 'INR', 10000, attempt_status,
            CASE WHEN card THEN 'Visa ····1111' ELSE 'success@sandbox' END, CASE WHEN card THEN 'Visa' END, CASE WHEN card THEN '1111' END,
            CASE WHEN taken THEN lower(method) || '_' || n END, '2026-11-24T12:01:00Z', '2026-11-24T12:01:02Z', '2026-11-24T12:11:00Z',
            CASE WHEN taken THEN '2026-11-24T12:01:02Z'::timestamptz END, CASE WHEN taken THEN 'gp_pay_025_' || n END,
            CASE WHEN attempt_status = 'REFUNDED' THEN 'gp_rfd_025_' || n END,
            CASE WHEN attempt_status = 'REFUNDED' THEN '2026-11-24T12:05:00Z'::timestamptz END,
            CASE attempt_status WHEN 'STARTED' THEN 1 WHEN 'CAPTURED' THEN 3 ELSE 4 END);
    INSERT INTO gateway.payment_attempt_event (attempt_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (attempt_id, 1, NULL, 'STARTED', '2026-11-24T12:01:00Z', 'ATTEMPT_STARTED');
    IF taken THEN
        INSERT INTO gateway.payment_attempt_event (attempt_id, sequence, from_status, to_status, occurred_at, reason) VALUES
            (attempt_id, 2, 'STARTED', 'AUTHORIZED', '2026-11-24T12:01:01Z', 'AUTHORIZED'),
            (attempt_id, 3, 'AUTHORIZED', 'CAPTURED', '2026-11-24T12:01:02Z', 'CAPTURED');
    END IF;
    IF attempt_status = 'REFUNDED' THEN
        INSERT INTO gateway.payment_attempt_event (attempt_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (attempt_id, 4, 'CAPTURED', 'REFUNDED', '2026-11-24T12:05:00Z', 'REFUNDED');
    END IF;
    RETURN order_id;
END $$;

-- The network's dispute of order n's payment, with its first event. The other values can be changed to break a rule.
CREATE FUNCTION pg_temp.dispute(
    n INT, amount NUMERIC, client TEXT DEFAULT 'client-025', asset TEXT DEFAULT 'INR', of_attempt INT DEFAULT NULL,
    case_id TEXT DEFAULT NULL, reason TEXT DEFAULT 'FRAUD', respond_by TIMESTAMPTZ DEFAULT '2026-12-04T10:00:00Z') RETURNS UUID
LANGUAGE plpgsql AS $$
DECLARE
    dispute_id UUID := pg_temp.dispute_id(n);
BEGIN
    INSERT INTO gateway.card_dispute (
        dispute_id, order_id, attempt_id, client_id, network_case_id, amount_asset_key, amount, reason, status, opened_at, respond_by,
        created_at, updated_at, row_version)
    VALUES (dispute_id, pg_temp.order_id(n), pg_temp.attempt_id(coalesce(of_attempt, n)), client, coalesce(case_id, 'sbx_cbk_025_' || n),
            asset, amount, reason, 'OPEN', '2026-11-27T10:00:00Z', respond_by, '2026-11-27T10:00:01Z', '2026-11-27T10:00:01Z', 1);
    INSERT INTO gateway.card_dispute_event (dispute_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (dispute_id, 1, NULL, 'OPEN', '2026-11-27T10:00:01Z', 'DISPUTE_OPENED');
    RETURN dispute_id;
END $$;

-- The same, stored without any history (to break a history rule).
CREATE FUNCTION pg_temp.bare_dispute(n INT) RETURNS UUID LANGUAGE plpgsql AS $$
DECLARE
    dispute_id UUID := pg_temp.dispute_id(n);
BEGIN
    INSERT INTO gateway.card_dispute (
        dispute_id, order_id, attempt_id, client_id, network_case_id, amount_asset_key, amount, reason, status, opened_at, respond_by,
        created_at, updated_at, row_version)
    VALUES (dispute_id, pg_temp.order_id(n), pg_temp.attempt_id(n), 'client-025', 'sbx_cbk_025_' || n, 'INR', 1, 'FRAUD', 'OPEN',
            now(), now() + interval '7 days', now(), now(), 1);
    RETURN dispute_id;
END $$;

-- A pending refund (number k) by the merchant of order n's payment, with its first event.
CREATE FUNCTION pg_temp.refund(n INT, k INT, amount NUMERIC) RETURNS UUID LANGUAGE plpgsql AS $$
DECLARE
    refund_id UUID := ('b0000000-0000-0000-0025-' || lpad((n * 100 + k)::text, 12, '0'))::uuid;
BEGIN
    INSERT INTO gateway.merchant_refund (
        refund_id, order_id, attempt_id, client_id, amount_asset_key, amount, reason, provider_refund_id, status, created_at, updated_at,
        refunded_at, row_version)
    VALUES (refund_id, pg_temp.order_id(n), pg_temp.attempt_id(n), 'client-025', 'INR', amount, 'Item returned by the customer.',
            'gp_mrf_' || replace(refund_id::text, '-', ''), 'PENDING', '2026-11-25T10:00:00Z', '2026-11-25T10:00:00Z', NULL, 1);
    INSERT INTO gateway.merchant_refund_event (refund_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (refund_id, 1, NULL, 'PENDING', '2026-11-25T10:00:00Z', 'REFUND_REQUESTED');
    RETURN refund_id;
END $$;

-- The gateway gives order n's payment back to the customer in full, as it does for a payment held for risk.
CREATE FUNCTION pg_temp.give_back(n INT) RETURNS VOID LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO gateway.payment_attempt_event (attempt_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.attempt_id(n), 4, 'CAPTURED', 'REFUNDED', now(), 'REFUNDED');
    UPDATE gateway.payment_attempt
       SET status = 'REFUNDED', refund_id = 'gp_rfd_025_' || n, refunded_at = now(), updated_at = now(), row_version = row_version + 1
     WHERE attempt_id = pg_temp.attempt_id(n);
END $$;

SELECT pg_temp.paid_order(1, 'COMPLETED');
SELECT pg_temp.paid_order(2, 'CRYPTO_SENT');
SELECT pg_temp.paid_order(3, 'COMPLETED', 'REFUNDED');
SELECT pg_temp.paid_order(4, 'COMPLETED');
SELECT pg_temp.paid_order(5, 'COMPLETED', 'STARTED');
SELECT pg_temp.paid_order(6, 'COMPLETED', 'CAPTURED', 'UPI');
SELECT pg_temp.paid_order(7, 'COMPLETED');
SELECT pg_temp.paid_order(8, 'REFUND_PENDING');
SELECT pg_temp.paid_order(9, 'COMPLETED');

DO $$
DECLARE
    first UUID;
    second UUID;
    change TEXT;
BEGIN
    first := pg_temp.dispute(1, 10000);
    SET CONSTRAINTS gateway.card_dispute_matches_history IMMEDIATE;
    SET CONSTRAINTS gateway.card_dispute_matches_history DEFERRED;
    RAISE NOTICE 'ok: a completed order''s card payment is disputed, for up to all of it';

    BEGIN
        PERFORM pg_temp.dispute(4, 10000.01);
        RAISE EXCEPTION 'FAILED: a dispute was for more than was taken';
    EXCEPTION WHEN SQLSTATE 'DP003' THEN
        RAISE NOTICE 'ok: a dispute is for no more than was taken';
    END;

    BEGIN
        PERFORM pg_temp.dispute(2, 1);
        RAISE EXCEPTION 'FAILED: a payment of an order the merchant was not yet paid for was disputed';
    EXCEPTION WHEN SQLSTATE 'DP003' THEN
        NULL;
    END;
    BEGIN
        PERFORM pg_temp.dispute(8, 1); -- its payment is still taken, but the gateway is giving it back in full
        RAISE EXCEPTION 'FAILED: a payment of an order being refunded was disputed';
    EXCEPTION WHEN SQLSTATE 'DP003' THEN
        RAISE NOTICE 'ok: a dispute is recorded only for an order the merchant was paid for';
    END;

    BEGIN
        PERFORM pg_temp.dispute(3, 1);
        RAISE EXCEPTION 'FAILED: a payment the gateway already gave back in full was disputed';
    EXCEPTION WHEN SQLSTATE 'DP003' THEN
        NULL;
    END;
    BEGIN
        PERFORM pg_temp.dispute(5, 1);
        RAISE EXCEPTION 'FAILED: a payment that was never taken was disputed';
    EXCEPTION WHEN SQLSTATE 'DP003' THEN
        RAISE NOTICE 'ok: only a payment the processor took and kept is disputed';
    END;

    BEGIN
        PERFORM pg_temp.dispute(6, 1);
        RAISE EXCEPTION 'FAILED: a UPI payment was recorded as a card dispute';
    EXCEPTION WHEN SQLSTATE 'DP003' THEN
        RAISE NOTICE 'ok: only a card payment is disputed';
    END;

    BEGIN
        -- Order 9's payment is not disputed and order 4 is completed: only the order check stands in the way.
        PERFORM pg_temp.dispute(4, 1, of_attempt => 9);
        RAISE EXCEPTION 'FAILED: a dispute of one order was recorded against another order''s payment';
    EXCEPTION WHEN SQLSTATE 'DP003' THEN
        NULL;
    END;
    BEGIN
        PERFORM pg_temp.dispute(4, 1, of_attempt => 99);
        RAISE EXCEPTION 'FAILED: a dispute was recorded for a payment that does not exist';
    EXCEPTION WHEN SQLSTATE 'DP003' THEN
        RAISE NOTICE 'ok: a dispute is of its own order''s payment';
    END;

    BEGIN
        PERFORM pg_temp.dispute(4, 1, client => 'client-025b');
        RAISE EXCEPTION 'FAILED: a dispute of one merchant''s payment was recorded for another merchant';
    EXCEPTION WHEN SQLSTATE 'DP003' THEN
        RAISE NOTICE 'ok: a dispute is recorded for the merchant that was paid';
    END;

    BEGIN
        PERFORM pg_temp.dispute(4, 1, asset => 'USD');
        RAISE EXCEPTION 'FAILED: a rupee payment was disputed in dollars';
    EXCEPTION WHEN SQLSTATE 'DP003' THEN
        RAISE NOTICE 'ok: a dispute is in the payment''s currency';
    END;

    BEGIN
        PERFORM pg_temp.dispute(4, 0);
        RAISE EXCEPTION 'FAILED: a dispute of nothing was recorded';
    EXCEPTION WHEN check_violation THEN
        NULL;
    END;
    BEGIN
        PERFORM pg_temp.dispute(4, -1);
        RAISE EXCEPTION 'FAILED: a dispute of less than nothing was recorded';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a dispute is for more than nothing';
    END;

    FOREACH change IN ARRAY ARRAY[
        '', ' sbx_cbk_4', 'sbx_cbk_4 ', 'sbx cbk 4', '-sbx_cbk_4', '_sbx_cbk_4', 'sbx_cbk_4' || chr(10), 'sbx/cbk/4', 'sbx.cbk.4',
        'sbx_cbk_é', repeat('a', 65)]
    LOOP
        BEGIN
            PERFORM pg_temp.dispute(4, 1, case_id => change);
            RAISE EXCEPTION 'FAILED: a network case was stored as %', quote_literal(change);
        EXCEPTION WHEN check_violation THEN
            NULL;
        END;
    END LOOP;
    second := pg_temp.dispute(4, 0.01, case_id => repeat('a', 64));
    RAISE NOTICE 'ok: a network case is 1 to 64 letters, digits, hyphens and underscores, starting with a letter or digit';

    BEGIN
        PERFORM pg_temp.dispute(9, 1, reason => 'CHARGEBACK');
        RAISE EXCEPTION 'FAILED: a dispute was stored with a reason the gateway does not know';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a dispute''s reason is one the gateway knows';
    END;

    BEGIN
        PERFORM pg_temp.dispute(9, 1, respond_by => '2026-11-27T10:00:00Z');
        RAISE EXCEPTION 'FAILED: a dispute had to be answered by the moment it opened';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: the merchant''s deadline is after the dispute opened';
    END;

    BEGIN
        INSERT INTO gateway.card_dispute (
            dispute_id, order_id, attempt_id, client_id, network_case_id, amount_asset_key, amount, reason, status, opened_at, respond_by,
            created_at, updated_at, row_version)
        VALUES (pg_temp.dispute_id(9), pg_temp.order_id(9), pg_temp.attempt_id(9), 'client-025', 'sbx_cbk_025_9', 'INR', 1, 'FRAUD', 'REOPENED',
                now(), now() + interval '7 days', now(), now(), 1);
        RAISE EXCEPTION 'FAILED: a dispute was stored in a status that does not exist';
    EXCEPTION WHEN foreign_key_violation THEN
        RAISE NOTICE 'ok: a dispute''s status is one the database knows';
    END;

    BEGIN
        INSERT INTO gateway.card_dispute (
            dispute_id, order_id, attempt_id, client_id, network_case_id, amount_asset_key, amount, reason, status, opened_at, respond_by,
            created_at, updated_at, row_version)
        VALUES (pg_temp.dispute_id(9), pg_temp.order_id(9), pg_temp.attempt_id(9), 'client-025', 'sbx_cbk_025_9', 'INR', 1, 'FRAUD', 'OPEN',
                now(), now() + interval '7 days', now(), now(), 0);
        RAISE EXCEPTION 'FAILED: a dispute was stored at version 0';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a dispute is stored at version 1 or later';
    END;

    BEGIN
        -- The same payment again, recorded under its own order this time: only the one-dispute rule stands in the way.
        INSERT INTO gateway.card_dispute (
            dispute_id, order_id, attempt_id, client_id, network_case_id, amount_asset_key, amount, reason, status, opened_at, respond_by,
            created_at, updated_at, row_version)
        VALUES (gen_random_uuid(), pg_temp.order_id(1), pg_temp.attempt_id(1), 'client-025', 'sbx_cbk_025_again', 'INR', 1, 'FRAUD', 'OPEN',
                now(), now() + interval '7 days', now(), now(), 1);
        RAISE EXCEPTION 'FAILED: a payment was disputed twice';
    EXCEPTION WHEN unique_violation THEN
        RAISE NOTICE 'ok: a payment is disputed once';
    END;

    BEGIN
        PERFORM pg_temp.dispute(9, 1, case_id => 'sbx_cbk_025_1');
        RAISE EXCEPTION 'FAILED: two disputes shared the network''s case';
    EXCEPTION WHEN unique_violation THEN
        RAISE NOTICE 'ok: every dispute has its own network case';
    END;

    -- A payment the merchant refunded in part is still disputed: the network knows what it gave back and takes what it takes,
    -- up to all of the payment, and the books record what it took.
    PERFORM pg_temp.refund(7, 1, 2500);
    PERFORM pg_temp.dispute(7, 10000);
    RAISE NOTICE 'ok: a payment the merchant refunded in part is still disputed, for up to all of it';

    BEGIN
        PERFORM pg_temp.refund(7, 2, 1);
        RAISE EXCEPTION 'FAILED: a disputed payment was refunded by the merchant as well';
    EXCEPTION WHEN SQLSTATE 'RF003' THEN
        NULL;
    END;
    BEGIN
        PERFORM pg_temp.refund(4, 1, 1); -- disputed for one paisa only
        RAISE EXCEPTION 'FAILED: a payment disputed in part was refunded by the merchant as well';
    EXCEPTION WHEN SQLSTATE 'RF003' THEN
        RAISE NOTICE 'ok: a disputed payment is never also refunded by the merchant';
    END;

    BEGIN
        PERFORM pg_temp.give_back(1);
        RAISE EXCEPTION 'FAILED: a disputed payment was given back in full as well';
    EXCEPTION WHEN SQLSTATE 'DP003' THEN
        NULL;
    END;
    PERFORM pg_temp.give_back(8);
    RAISE NOTICE 'ok: a disputed payment is never also given back in full, while others still are';

    -- The history.
    BEGIN
        INSERT INTO gateway.card_dispute_event (dispute_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (first, 2, 'OPEN', 'OPEN', now(), 'REOPENED');
        RAISE EXCEPTION 'FAILED: a dispute took a step that is not allowed';
    EXCEPTION WHEN foreign_key_violation THEN
        RAISE NOTICE 'ok: a dispute takes only legal steps';
    END;

    BEGIN
        INSERT INTO gateway.card_dispute_event (dispute_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (first, 3, 'OPEN', 'OPEN', now(), 'REOPENED');
        RAISE EXCEPTION 'FAILED: an event skipped one in the history';
    EXCEPTION WHEN SQLSTATE 'DP001' THEN
        NULL;
    END;
    BEGIN
        INSERT INTO gateway.card_dispute_event (dispute_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (first, 1, NULL, 'OPEN', now(), 'DISPUTE_OPENED');
        RAISE EXCEPTION 'FAILED: an event was recorded twice';
    EXCEPTION WHEN unique_violation THEN
        RAISE NOTICE 'ok: each event continues from the one before it';
    END;

    BEGIN
        INSERT INTO gateway.card_dispute_event (dispute_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (first, 2, 'OPEN', 'OPEN', now(), 'opened again by hand');
        RAISE EXCEPTION 'FAILED: an event''s reason was free text';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: an event''s reason is a code, never free text';
    END;

    BEGIN
        INSERT INTO gateway.card_dispute_event (dispute_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (first, 2, NULL, 'OPEN', now(), 'REOPENED');
        RAISE EXCEPTION 'FAILED: a later event did not say where it came from';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: every event after the first says where it came from';
    END;

    -- Order 9's payment, disputed with a broken history each time (each attempt is undone before the next).
    BEGIN
        PERFORM pg_temp.bare_dispute(9);
        INSERT INTO gateway.card_dispute_event (dispute_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.dispute_id(9), 1, 'OPEN', 'OPEN', now(), 'DISPUTE_OPENED');
        RAISE EXCEPTION 'FAILED: a dispute''s history began with a step from somewhere';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a dispute''s history begins with its opening';
    END;

    BEGIN
        PERFORM pg_temp.bare_dispute(9);
        INSERT INTO gateway.card_dispute_event (dispute_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.dispute_id(9), 2, 'OPEN', 'OPEN', now(), 'REOPENED');
        RAISE EXCEPTION 'FAILED: a dispute''s history began at its second step';
    EXCEPTION WHEN SQLSTATE 'DP001' THEN
        RAISE NOTICE 'ok: a dispute''s history begins at its first step';
    END;

    BEGIN
        PERFORM pg_temp.bare_dispute(9);
        SET CONSTRAINTS gateway.card_dispute_matches_history IMMEDIATE;
        RAISE EXCEPTION 'FAILED: a dispute was kept without any history';
    EXCEPTION WHEN SQLSTATE 'DP001' THEN
        RAISE NOTICE 'ok: a dispute is never kept without its history';
    END;
    SET CONSTRAINTS gateway.card_dispute_matches_history DEFERRED;

    -- What a dispute is.
    UPDATE gateway.card_dispute SET updated_at = now(), row_version = 2 WHERE dispute_id = first;
    RAISE NOTICE 'ok: a dispute changes by raising its version by one';

    FOREACH change IN ARRAY ARRAY[
        format('dispute_id = %L', gen_random_uuid()),
        format('order_id = %L', pg_temp.order_id(9)),
        format('attempt_id = %L', pg_temp.attempt_id(9)),
        'client_id = ''client-025b''',
        'network_case_id = ''sbx_cbk_changed''',
        'amount_asset_key = ''USD''',
        'amount = 5000',
        'reason = ''OTHER''',
        'opened_at = opened_at + interval ''1 second''',
        'respond_by = respond_by + interval ''1 day''',
        'created_at = created_at + interval ''1 second''']
    LOOP
        BEGIN
            EXECUTE format('UPDATE gateway.card_dispute SET %s, row_version = 3 WHERE dispute_id = %L', change, first);
            RAISE EXCEPTION 'FAILED: a dispute was changed (%)', change;
        EXCEPTION WHEN SQLSTATE 'DP002' THEN
            NULL;
        END;
    END LOOP;
    RAISE NOTICE 'ok: what a dispute is never changes';

    BEGIN
        UPDATE gateway.card_dispute SET updated_at = now() WHERE dispute_id = second;
        RAISE EXCEPTION 'FAILED: a dispute changed without raising its version';
    EXCEPTION WHEN SQLSTATE 'DP002' THEN
        NULL;
    END;
    BEGIN
        UPDATE gateway.card_dispute SET updated_at = now(), row_version = 3 WHERE dispute_id = second;
        RAISE EXCEPTION 'FAILED: a dispute''s version jumped by two';
    EXCEPTION WHEN SQLSTATE 'DP002' THEN
        RAISE NOTICE 'ok: each change raises the version by one';
    END;

    -- Every dispute kept so far has the history it ends with (and nothing is left to check before a truncate is tried).
    SET CONSTRAINTS gateway.card_dispute_matches_history, gateway.card_dispute_event_matches_status IMMEDIATE;
    SET CONSTRAINTS gateway.card_dispute_matches_history, gateway.card_dispute_event_matches_status DEFERRED;
    RAISE NOTICE 'ok: every dispute kept has the history it ends with';

    BEGIN
        DELETE FROM gateway.card_dispute WHERE dispute_id = second;
        RAISE EXCEPTION 'FAILED: a dispute was deleted';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        NULL;
    END;
    BEGIN
        UPDATE gateway.card_dispute_event SET reason = 'CHANGED' WHERE dispute_id = first AND sequence = 1;
        RAISE EXCEPTION 'FAILED: a dispute event was changed';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        NULL;
    END;
    BEGIN
        DELETE FROM gateway.card_dispute_event WHERE dispute_id = first;
        RAISE EXCEPTION 'FAILED: a dispute event was deleted';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        NULL;
    END;
    BEGIN
        TRUNCATE gateway.card_dispute_event;
        RAISE EXCEPTION 'FAILED: dispute events were truncated';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        NULL;
    END;
    BEGIN
        -- With the history's own guard set aside (until this block is undone), the disputes' guard alone stands in the way.
        ALTER TABLE gateway.card_dispute_event DISABLE TRIGGER card_dispute_event_no_truncate;
        TRUNCATE gateway.card_dispute CASCADE;
        RAISE EXCEPTION 'FAILED: disputes were truncated';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        RAISE NOTICE 'ok: disputes and their history are never deleted or changed';
    END;
END $$;

ROLLBACK;
