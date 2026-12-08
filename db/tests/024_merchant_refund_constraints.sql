-- Constraint tests for 024_merchant_refunds. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/024_merchant_refund_constraints.sql

BEGIN;

INSERT INTO gateway.asset (asset_key, kind, code, network, scale, network_fee_asset_key, name) VALUES
    ('INR', 'FIAT', 'INR', NULL, 2, NULL, 'Indian Rupee'),
    ('USD', 'FIAT', 'USD', NULL, 2, NULL, 'US Dollar'),
    ('ETH@ethereum', 'CRYPTO', 'ETH', 'ethereum', 18, 'ETH@ethereum', 'Ether'),
    ('USDC@ethereum', 'CRYPTO', 'USDC', 'ethereum', 6, 'ETH@ethereum', 'USD Coin on Ethereum')
ON CONFLICT (asset_key) DO NOTHING;
INSERT INTO gateway.api_client (client_id, display_name, key_sha256) VALUES
    ('client-024', 'Test client', repeat('4', 64)),
    ('client-024b', 'Other test client', repeat('5', 64));

CREATE FUNCTION pg_temp.order_id(n INT) RETURNS UUID LANGUAGE sql AS $$
    SELECT ('80000000-0000-0000-0024-' || lpad(n::text, 12, '0'))::uuid;
$$;

CREATE FUNCTION pg_temp.attempt_id(n INT) RETURNS UUID LANGUAGE sql AS $$
    SELECT ('a0000000-0000-0000-0024-' || lpad(n::text, 12, '0'))::uuid;
$$;

-- Order n of client-024, in the given status, with one card payment of 10,000 INR (attempt n) in the given status.
CREATE FUNCTION pg_temp.paid_order(n INT, order_status TEXT, attempt_status TEXT DEFAULT 'CAPTURED') RETURNS UUID LANGUAGE plpgsql AS $$
DECLARE
    quote_id UUID := ('70000000-0000-0000-0024-' || lpad(n::text, 12, '0'))::uuid;
    order_id UUID := pg_temp.order_id(n);
    attempt_id UUID := pg_temp.attempt_id(n);
    taken BOOLEAN := attempt_status IN ('CAPTURED', 'REFUNDED');
BEGIN
    INSERT INTO gateway.quote (
        quote_id, client_id, source_asset_key, source_amount, service_fee, net_source_amount,
        destination_asset_key, gross_destination_amount, network_fee, destination_amount,
        market_rate, customer_rate, pivot_asset_key, pivot_amount, price_path, pricing_policy_version, created_at, expires_at)
    VALUES (quote_id, 'client-024', 'INR', 10000, 150, 9850, 'USDC@ethereum', 115.64885, 1.5, 114.14885, 0.0118, 0.011741, 'USD', 118,
            '[]', 'test', '2026-11-24T12:00:00Z', '2026-11-24T12:01:00Z');
    INSERT INTO gateway.payment_order (
        order_id, client_id, customer_id, quote_id, destination_address, status, payment_deadline, created_at, updated_at)
    VALUES (order_id, 'client-024', 'cust_verified', quote_id, '0x1111111111111111111111111111111111111111', order_status,
            '2026-11-24T12:15:00Z', '2026-11-24T12:00:30Z', '2026-11-24T12:30:00Z');
    INSERT INTO gateway.payment_attempt (
        attempt_id, order_id, client_id, method, amount_asset_key, amount, status, instrument_label, instrument_brand, instrument_last4,
        rail_reference, created_at, updated_at, expires_at, captured_at, provider_payment_id, refund_id, refunded_at, row_version)
    VALUES (attempt_id, order_id, 'client-024', 'CARD', 'INR', 10000, attempt_status, 'Visa ····1111', 'Visa', '1111',
            CASE WHEN taken THEN 'card_' || n END, '2026-11-24T12:01:00Z', '2026-11-24T12:01:02Z', '2026-11-24T12:11:00Z',
            CASE WHEN taken THEN '2026-11-24T12:01:02Z'::timestamptz END, CASE WHEN taken THEN 'gp_pay_024_' || n END,
            CASE WHEN attempt_status = 'REFUNDED' THEN 'gp_rfd_024_' || n END,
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

-- A pending refund (number k) of order n's payment, with its first event. The other values can be changed to break a rule.
CREATE FUNCTION pg_temp.refund(
    n INT, k INT, amount NUMERIC, client TEXT DEFAULT 'client-024', asset TEXT DEFAULT 'INR',
    reason TEXT DEFAULT 'Item returned by the customer.', of_attempt INT DEFAULT NULL) RETURNS UUID LANGUAGE plpgsql AS $$
DECLARE
    refund_id UUID := ('b0000000-0000-0000-0024-' || lpad((n * 100 + k)::text, 12, '0'))::uuid;
BEGIN
    INSERT INTO gateway.merchant_refund (
        refund_id, order_id, attempt_id, client_id, amount_asset_key, amount, reason, provider_refund_id, status, created_at, updated_at,
        refunded_at, row_version)
    VALUES (refund_id, pg_temp.order_id(n), pg_temp.attempt_id(coalesce(of_attempt, n)), client, asset, amount, reason,
            'gp_mrf_' || replace(refund_id::text, '-', ''), 'PENDING', '2026-11-25T10:00:00Z', '2026-11-25T10:00:00Z', NULL, 1);
    INSERT INTO gateway.merchant_refund_event (refund_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (refund_id, 1, NULL, 'PENDING', '2026-11-25T10:00:00Z', 'REFUND_REQUESTED');
    RETURN refund_id;
END $$;

-- Refund k of order 4's payment, for one rupee, stored in the given status without any history (to break a history rule).
CREATE FUNCTION pg_temp.bare_refund_id(k INT) RETURNS UUID LANGUAGE sql AS $$
    SELECT ('b0000000-0000-0000-0024-' || lpad(k::text, 12, '0'))::uuid;
$$;

CREATE FUNCTION pg_temp.bare_refund(k INT, refund_status TEXT) RETURNS UUID LANGUAGE plpgsql AS $$
DECLARE
    refund_id UUID := pg_temp.bare_refund_id(k);
BEGIN
    INSERT INTO gateway.merchant_refund (
        refund_id, order_id, attempt_id, client_id, amount_asset_key, amount, reason, provider_refund_id, status, created_at, updated_at,
        refunded_at, row_version)
    VALUES (refund_id, pg_temp.order_id(4), pg_temp.attempt_id(4), 'client-024', 'INR', 1, 'Returned.',
            'gp_mrf_' || replace(refund_id::text, '-', ''), refund_status, now(), now(),
            CASE WHEN refund_status = 'SUCCEEDED' THEN now() END, 1);
    RETURN refund_id;
END $$;

SELECT pg_temp.paid_order(1, 'COMPLETED');
SELECT pg_temp.paid_order(2, 'CRYPTO_SENT');
SELECT pg_temp.paid_order(3, 'COMPLETED', 'REFUNDED');
SELECT pg_temp.paid_order(4, 'COMPLETED');
SELECT pg_temp.paid_order(5, 'COMPLETED', 'STARTED');

DO $$
DECLARE
    first UUID;
    second UUID;
    change TEXT;
BEGIN
    first := pg_temp.refund(1, 1, 4000);
    second := pg_temp.refund(1, 2, 6000);
    SET CONSTRAINTS gateway.merchant_refund_matches_history IMMEDIATE;
    SET CONSTRAINTS gateway.merchant_refund_matches_history DEFERRED;
    RAISE NOTICE 'ok: a completed order''s payment is refunded in parts, up to all of it';

    BEGIN
        PERFORM pg_temp.refund(1, 3, 0.01);
        RAISE EXCEPTION 'FAILED: refunds came to more than was taken';
    EXCEPTION WHEN SQLSTATE 'RF003' THEN
        RAISE NOTICE 'ok: a payment''s refunds never come to more than was taken';
    END;

    BEGIN
        PERFORM pg_temp.refund(2, 1, 1);
        RAISE EXCEPTION 'FAILED: a merchant refunded an order it was not yet paid for';
    EXCEPTION WHEN SQLSTATE 'RF003' THEN
        RAISE NOTICE 'ok: a merchant refunds only an order it was paid for';
    END;

    BEGIN
        PERFORM pg_temp.refund(3, 1, 1);
        RAISE EXCEPTION 'FAILED: a payment the gateway already gave back was refunded again';
    EXCEPTION WHEN SQLSTATE 'RF003' THEN
        NULL;
    END;
    BEGIN
        PERFORM pg_temp.refund(5, 1, 1);
        RAISE EXCEPTION 'FAILED: a payment that was never taken was refunded';
    EXCEPTION WHEN SQLSTATE 'RF003' THEN
        RAISE NOTICE 'ok: only a payment the processor took and kept is refunded';
    END;

    BEGIN
        -- Order 1's payment is refunded in full, order 4's not at all: only the order check stands in the way.
        PERFORM pg_temp.refund(1, 4, 1, of_attempt => 4);
        RAISE EXCEPTION 'FAILED: a refund of one order was taken from another order''s payment';
    EXCEPTION WHEN SQLSTATE 'RF003' THEN
        NULL;
    END;
    BEGIN
        PERFORM pg_temp.refund(4, 1, 1, of_attempt => 99);
        RAISE EXCEPTION 'FAILED: a refund was recorded for a payment that does not exist';
    EXCEPTION WHEN SQLSTATE 'RF003' THEN
        RAISE NOTICE 'ok: a refund is taken from its own order''s payment';
    END;

    BEGIN
        PERFORM pg_temp.refund(4, 1, 1, client => 'client-024b');
        RAISE EXCEPTION 'FAILED: one merchant refunded another merchant''s payment';
    EXCEPTION WHEN SQLSTATE 'RF003' THEN
        RAISE NOTICE 'ok: a merchant refunds only its own payments';
    END;

    BEGIN
        PERFORM pg_temp.refund(4, 1, 1, asset => 'USD');
        RAISE EXCEPTION 'FAILED: a rupee payment was refunded in dollars';
    EXCEPTION WHEN SQLSTATE 'RF003' THEN
        RAISE NOTICE 'ok: a refund is in the payment''s currency';
    END;

    BEGIN
        PERFORM pg_temp.refund(4, 1, 0);
        RAISE EXCEPTION 'FAILED: a refund of nothing was recorded';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a refund is for more than nothing';
    END;

    BEGIN
        PERFORM pg_temp.refund(4, 1, 1, reason => 'Card 4111 1111 1111 1111 refunded');
        RAISE EXCEPTION 'FAILED: a reason held a card number';
    EXCEPTION WHEN check_violation THEN
        NULL;
    END;
    BEGIN
        PERFORM pg_temp.refund(4, 1, 1, reason => 'Card 4111-1111-1111-1111');
        RAISE EXCEPTION 'FAILED: a reason held a card number with hyphens';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a reason never holds a card number';
    END;

    BEGIN
        PERFORM pg_temp.refund(4, 1, 1, reason => ' Returned.');
        RAISE EXCEPTION 'FAILED: an untrimmed reason was stored';
    EXCEPTION WHEN check_violation THEN
        NULL;
    END;
    BEGIN
        PERFORM pg_temp.refund(4, 1, 1, reason => '');
        RAISE EXCEPTION 'FAILED: a refund was recorded without a reason';
    EXCEPTION WHEN check_violation THEN
        NULL;
    END;
    BEGIN
        PERFORM pg_temp.refund(4, 1, 1, reason => repeat('a', 501));
        RAISE EXCEPTION 'FAILED: a reason longer than 500 characters was stored';
    EXCEPTION WHEN check_violation THEN
        NULL;
    END;
    PERFORM pg_temp.refund(4, 1, 1, reason => repeat('a', 500) );
    PERFORM pg_temp.refund(4, 2, 1, reason => 'Order 123456789012 returned');
    RAISE NOTICE 'ok: a reason is trimmed, 1 to 500 characters, and may hold shorter numbers';

    BEGIN
        INSERT INTO gateway.merchant_refund (
            refund_id, order_id, attempt_id, client_id, amount_asset_key, amount, reason, provider_refund_id, status, created_at, updated_at,
            refunded_at, row_version)
        VALUES (gen_random_uuid(), pg_temp.order_id(4), pg_temp.attempt_id(4), 'client-024', 'INR', 1, 'Returned.',
                'gp_rfd_00000000000000000000000000000001', 'PENDING', now(), now(), NULL, 1);
        RAISE EXCEPTION 'FAILED: a refund was stored with another kind of identifier';
    EXCEPTION WHEN check_violation THEN
        NULL;
    END;
    BEGIN
        INSERT INTO gateway.merchant_refund (
            refund_id, order_id, attempt_id, client_id, amount_asset_key, amount, reason, provider_refund_id, status, created_at, updated_at,
            refunded_at, row_version)
        SELECT gen_random_uuid(), order_id, attempt_id, client_id, amount_asset_key, 1, reason, provider_refund_id, 'PENDING', now(), now(), NULL, 1
          FROM gateway.merchant_refund WHERE order_id = pg_temp.order_id(4) LIMIT 1;
        RAISE EXCEPTION 'FAILED: two refunds shared the processor''s identifier';
    EXCEPTION WHEN unique_violation THEN
        RAISE NOTICE 'ok: every refund has its own processor identifier, in the processor''s format';
    END;

    BEGIN
        INSERT INTO gateway.merchant_refund (
            refund_id, order_id, attempt_id, client_id, amount_asset_key, amount, reason, provider_refund_id, status, created_at, updated_at,
            refunded_at, row_version)
        VALUES (gen_random_uuid(), pg_temp.order_id(4), pg_temp.attempt_id(4), 'client-024', 'INR', 1, 'Returned.',
                'gp_mrf_00000000000000000000000000000002', 'SUCCEEDED', now(), now(), NULL, 1);
        RAISE EXCEPTION 'FAILED: a refund succeeded without a refund time';
    EXCEPTION WHEN check_violation THEN
        NULL;
    END;
    BEGIN
        INSERT INTO gateway.merchant_refund (
            refund_id, order_id, attempt_id, client_id, amount_asset_key, amount, reason, provider_refund_id, status, created_at, updated_at,
            refunded_at, row_version)
        VALUES (gen_random_uuid(), pg_temp.order_id(4), pg_temp.attempt_id(4), 'client-024', 'INR', 1, 'Returned.',
                'gp_mrf_00000000000000000000000000000003', 'PENDING', now(), now(), now(), 1);
        RAISE EXCEPTION 'FAILED: a pending refund had a refund time';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a refund time comes with a refund that succeeded, and only then';
    END;

    -- The history.
    BEGIN
        INSERT INTO gateway.merchant_refund_event (refund_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (second, 2, 'PENDING', 'PENDING', now(), 'REQUESTED_AGAIN');
        RAISE EXCEPTION 'FAILED: a refund took a step that is not allowed';
    EXCEPTION WHEN foreign_key_violation THEN
        RAISE NOTICE 'ok: a refund takes only legal steps';
    END;

    BEGIN
        INSERT INTO gateway.merchant_refund_event (refund_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (second, 3, 'PENDING', 'SUCCEEDED', now(), 'REFUNDED');
        RAISE EXCEPTION 'FAILED: an event skipped one in the history';
    EXCEPTION WHEN SQLSTATE 'RF001' THEN
        RAISE NOTICE 'ok: each event continues from the one before it';
    END;

    BEGIN
        INSERT INTO gateway.merchant_refund_event (refund_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (second, 2, 'PENDING', 'SUCCEEDED', now(), 'refunded by hand');
        RAISE EXCEPTION 'FAILED: an event''s reason was free text';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: an event''s reason is a code, never free text';
    END;

    BEGIN
        INSERT INTO gateway.merchant_refund_event (refund_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (second, 2, NULL, 'SUCCEEDED', now(), 'REFUNDED');
        RAISE EXCEPTION 'FAILED: a later event did not say where it came from';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: every event after the first says where it came from';
    END;

    -- Refunds 490 to 492 of order 4's payment, each stored with a broken history.
    BEGIN
        PERFORM pg_temp.bare_refund(490, 'SUCCEEDED');
        INSERT INTO gateway.merchant_refund_event (refund_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.bare_refund_id(490), 1, NULL, 'SUCCEEDED', now(), 'REFUNDED');
        RAISE EXCEPTION 'FAILED: a refund''s history began with the money already back';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a refund''s history begins with its request';
    END;

    BEGIN
        PERFORM pg_temp.bare_refund(491, 'SUCCEEDED');
        INSERT INTO gateway.merchant_refund_event (refund_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.bare_refund_id(491), 2, 'PENDING', 'SUCCEEDED', now(), 'REFUNDED');
        RAISE EXCEPTION 'FAILED: a refund''s history began at its second step';
    EXCEPTION WHEN SQLSTATE 'RF001' THEN
        RAISE NOTICE 'ok: a refund''s history begins at its first step';
    END;

    BEGIN
        PERFORM pg_temp.bare_refund(492, 'PENDING');
        SET CONSTRAINTS gateway.merchant_refund_matches_history IMMEDIATE;
        RAISE EXCEPTION 'FAILED: a refund was kept without any history';
    EXCEPTION WHEN SQLSTATE 'RF001' THEN
        RAISE NOTICE 'ok: a refund is never kept without its history';
    END;
    SET CONSTRAINTS gateway.merchant_refund_matches_history DEFERRED;

    BEGIN
        UPDATE gateway.merchant_refund SET status = 'SUCCEEDED', refunded_at = now(), row_version = 2 WHERE refund_id = second;
        SET CONSTRAINTS gateway.merchant_refund_matches_history IMMEDIATE;
        RAISE EXCEPTION 'FAILED: a refund changed status without a matching event';
    EXCEPTION WHEN SQLSTATE 'RF001' THEN
        RAISE NOTICE 'ok: a refund''s status is where its history ends';
    END;
    SET CONSTRAINTS gateway.merchant_refund_matches_history DEFERRED;

    INSERT INTO gateway.merchant_refund_event (refund_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (first, 2, 'PENDING', 'SUCCEEDED', '2026-11-25T10:00:02Z', 'REFUNDED');
    UPDATE gateway.merchant_refund
       SET status = 'SUCCEEDED', refunded_at = '2026-11-25T10:00:01Z', updated_at = '2026-11-25T10:00:02Z', row_version = 2
     WHERE refund_id = first;
    SET CONSTRAINTS gateway.merchant_refund_matches_history IMMEDIATE;
    SET CONSTRAINTS gateway.merchant_refund_matches_history DEFERRED;
    RAISE NOTICE 'ok: a pending refund succeeds with its event, raising its version by one';

    -- What a refund is, and a finished refund.
    BEGIN
        UPDATE gateway.merchant_refund SET amount = 5000, row_version = 2 WHERE refund_id = second;
        RAISE EXCEPTION 'FAILED: a refund''s amount was changed';
    EXCEPTION WHEN SQLSTATE 'RF002' THEN
        NULL;
    END;
    BEGIN
        UPDATE gateway.merchant_refund SET reason = 'Something else.', row_version = 2 WHERE refund_id = second;
        RAISE EXCEPTION 'FAILED: a refund''s reason was changed';
    EXCEPTION WHEN SQLSTATE 'RF002' THEN
        NULL;
    END;
    BEGIN
        UPDATE gateway.merchant_refund SET client_id = 'client-024b', row_version = 2 WHERE refund_id = second;
        RAISE EXCEPTION 'FAILED: a refund was moved to another merchant';
    EXCEPTION WHEN SQLSTATE 'RF002' THEN
        NULL;
    END;
    FOREACH change IN ARRAY ARRAY[
        format('refund_id = %L', gen_random_uuid()),
        format('order_id = %L', pg_temp.order_id(4)),
        format('attempt_id = %L', pg_temp.attempt_id(4)),
        'amount_asset_key = ''USD''',
        format('provider_refund_id = %L', 'gp_mrf_' || repeat('e', 32)),
        'created_at = created_at + interval ''1 second''']
    LOOP
        BEGIN
            EXECUTE format('UPDATE gateway.merchant_refund SET %s, row_version = 2 WHERE refund_id = %L', change, second);
            RAISE EXCEPTION 'FAILED: a refund was changed (%)', change;
        EXCEPTION WHEN SQLSTATE 'RF002' THEN
            NULL;
        END;
    END LOOP;
    RAISE NOTICE 'ok: what a refund is never changes';

    BEGIN
        UPDATE gateway.merchant_refund SET updated_at = now(), row_version = 3 WHERE refund_id = first;
        RAISE EXCEPTION 'FAILED: a finished refund was changed';
    EXCEPTION WHEN SQLSTATE 'RF002' THEN
        RAISE NOTICE 'ok: a finished refund stays as it is';
    END;

    BEGIN
        UPDATE gateway.merchant_refund SET updated_at = now() WHERE refund_id = second;
        RAISE EXCEPTION 'FAILED: a refund changed without raising its version';
    EXCEPTION WHEN SQLSTATE 'RF002' THEN
        NULL;
    END;
    BEGIN
        UPDATE gateway.merchant_refund SET updated_at = now(), row_version = 3 WHERE refund_id = second;
        RAISE EXCEPTION 'FAILED: a refund''s version jumped by two';
    EXCEPTION WHEN SQLSTATE 'RF002' THEN
        RAISE NOTICE 'ok: each change raises the version by one';
    END;

    BEGIN
        DELETE FROM gateway.merchant_refund WHERE refund_id = second;
        RAISE EXCEPTION 'FAILED: a refund was deleted';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        NULL;
    END;
    BEGIN
        UPDATE gateway.merchant_refund_event SET reason = 'CHANGED' WHERE refund_id = first AND sequence = 1;
        RAISE EXCEPTION 'FAILED: a refund event was changed';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        NULL;
    END;
    BEGIN
        DELETE FROM gateway.merchant_refund_event WHERE refund_id = first;
        RAISE EXCEPTION 'FAILED: a refund event was deleted';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        NULL;
    END;
    BEGIN
        TRUNCATE gateway.merchant_refund_event;
        RAISE EXCEPTION 'FAILED: refund events were truncated';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        NULL;
    END;
    BEGIN
        -- With the history's own guard set aside (until this block is undone), the refunds' guard alone stands in the way.
        ALTER TABLE gateway.merchant_refund_event DISABLE TRIGGER merchant_refund_event_no_truncate;
        TRUNCATE gateway.merchant_refund CASCADE;
        RAISE EXCEPTION 'FAILED: refunds were truncated';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        RAISE NOTICE 'ok: refunds and their history are never deleted or changed';
    END;

    -- The other way round: the gateway never gives back in full a payment the merchant has refunded any of.
    BEGIN
        INSERT INTO gateway.payment_attempt_event (attempt_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.attempt_id(1), 4, 'CAPTURED', 'REFUNDED', now(), 'REFUNDED');
        UPDATE gateway.payment_attempt
           SET status = 'REFUNDED', refund_id = 'gp_rfd_024_1', refunded_at = now(), updated_at = now(), row_version = row_version + 1
         WHERE attempt_id = pg_temp.attempt_id(1);
        RAISE EXCEPTION 'FAILED: a payment the merchant refunded was given back again in full';
    EXCEPTION WHEN SQLSTATE 'RF003' THEN
        NULL;
    END;
    PERFORM pg_temp.paid_order(6, 'REFUND_PENDING');
    INSERT INTO gateway.payment_attempt_event (attempt_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.attempt_id(6), 4, 'CAPTURED', 'REFUNDED', now(), 'REFUNDED');
    UPDATE gateway.payment_attempt
       SET status = 'REFUNDED', refund_id = 'gp_rfd_024_6', refunded_at = now(), updated_at = now(), row_version = row_version + 1
     WHERE attempt_id = pg_temp.attempt_id(6);
    RAISE NOTICE 'ok: a payment the merchant refunded is never given back again in full, while others still are';
END $$;

ROLLBACK;
