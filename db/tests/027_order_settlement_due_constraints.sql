-- Constraint tests for 027_order_settlement_due. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/027_order_settlement_due_constraints.sql
--
-- Three guards, one error code each: OR003 (the time the merchant falls due to be paid is set once, with the purchase, and never
-- changes), OR004 (the time agrees with the order's history, checked when the transaction ends) and OR005 (the crypto is sent no
-- earlier than the time). Every refusal below is checked for its own code, and where a guard refuses for two reasons, for its own
-- words too, so that a case cannot pass because some other guard refused it.

BEGIN;

INSERT INTO gateway.asset (asset_key, kind, code, network, scale, network_fee_asset_key, name) VALUES
    ('INR', 'FIAT', 'INR', NULL, 2, NULL, 'Indian Rupee'),
    ('USD', 'FIAT', 'USD', NULL, 2, NULL, 'US Dollar'),
    ('ETH@ethereum', 'CRYPTO', 'ETH', 'ethereum', 18, 'ETH@ethereum', 'Ether'),
    ('USDC@ethereum', 'CRYPTO', 'USDC', 'ethereum', 6, 'ETH@ethereum', 'USD Coin on Ethereum')
ON CONFLICT (asset_key) DO NOTHING;
INSERT INTO gateway.api_client (client_id, display_name, key_sha256) VALUES
    ('client-027', 'Test client', repeat('7', 64));

CREATE FUNCTION pg_temp.order_id(n INT) RETURNS UUID LANGUAGE sql AS $$
    SELECT ('80000000-0000-0000-0027-' || lpad(n::text, 12, '0'))::uuid;
$$;

-- Order n of client-027, with its quote, as it stands once the screening has approved it: ready to settle, with the history that
-- says so (created 12:00:30, paid 12:01:00, approved 12:01:05) and no time at which its merchant falls due to be paid.
CREATE FUNCTION pg_temp.ready_order(n INT) RETURNS UUID LANGUAGE plpgsql AS $$
DECLARE
    quote_id UUID := ('70000000-0000-0000-0027-' || lpad(n::text, 12, '0'))::uuid;
    the_order UUID := pg_temp.order_id(n);
BEGIN
    INSERT INTO gateway.quote (
        quote_id, client_id, source_asset_key, source_amount, service_fee, net_source_amount,
        destination_asset_key, gross_destination_amount, network_fee, destination_amount,
        market_rate, customer_rate, pivot_asset_key, pivot_amount, price_path, pricing_policy_version, created_at, expires_at)
    VALUES (quote_id, 'client-027', 'INR', 10000, 150, 9850, 'USDC@ethereum', 115.64885, 1.5, 114.14885, 0.0118, 0.011741, 'USD', 118,
            '[]', 'test', '2026-11-24T12:00:00Z', '2026-11-24T12:01:00Z');
    INSERT INTO gateway.payment_order (
        order_id, client_id, customer_id, quote_id, destination_address, status, payment_deadline, created_at, updated_at)
    VALUES (the_order, 'client-027', 'cust_verified', quote_id, '0x1111111111111111111111111111111111111111', 'READY_TO_SETTLE',
            '2026-11-24T12:15:00Z', '2026-11-24T12:00:30Z', '2026-11-24T12:01:05Z');
    INSERT INTO gateway.order_event (order_id, sequence, from_status, to_status, occurred_at, reason) VALUES
        (the_order, 1, NULL, 'AWAITING_FIAT_PAYMENT', '2026-11-24T12:00:30Z', 'ORDER_CREATED'),
        (the_order, 2, 'AWAITING_FIAT_PAYMENT', 'FIAT_RECEIVED', '2026-11-24T12:01:00Z', 'FIAT_CAPTURED'),
        (the_order, 3, 'FIAT_RECEIVED', 'READY_TO_SETTLE', '2026-11-24T12:01:05Z', 'SCREENING_APPROVED');
    RETURN the_order;
END $$;

-- The crypto is bought at the moment given (12:02:00 unless said), and the merchant falls due to be paid at the time given (none
-- at all, as an order bought before the migration has), as the store saves the step: the order moves, and the step is recorded.
CREATE FUNCTION pg_temp.buy(n INT, due TIMESTAMPTZ, moment TIMESTAMPTZ DEFAULT '2026-11-24T12:02:00Z') RETURNS VOID LANGUAGE plpgsql AS $$
BEGIN
    UPDATE gateway.payment_order
       SET status = 'CRYPTO_PURCHASED', settlement_due_at = due, updated_at = moment, row_version = row_version + 1
     WHERE order_id = pg_temp.order_id(n);
    INSERT INTO gateway.order_event (order_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.order_id(n), 4, 'READY_TO_SETTLE', 'CRYPTO_PURCHASED', moment, 'CRYPTO_PURCHASED');
END $$;

-- The merchant is sent its crypto at the moment given. Since 029 the gateway first decides what of the settlement goes to what the
-- merchant owes (nothing, here) and saves that, then sends the rest, as the store does: the row before its new event.
CREATE FUNCTION pg_temp.send(n INT, moment TIMESTAMPTZ) RETURNS VOID LANGUAGE plpgsql AS $$
BEGIN
    UPDATE gateway.payment_order
       SET set_off = '{"repaid": {"asset": "INR", "amount": "0"}, "taken": {"asset": "USDC@ethereum", "amount": "0"},
                       "rate": "0.0118", "decidedAt": "2026-11-24T12:02:00Z"}',
           row_version = row_version + 1
     WHERE order_id = pg_temp.order_id(n);
    UPDATE gateway.payment_order
       SET status = 'CRYPTO_SENT', transaction_hash = '0x' || repeat('a', 62) || lpad(n::text, 2, '0'),
           transfer = jsonb_build_object('amount', jsonb_build_object('asset', 'USDC@ethereum', 'amount', '114.14885')),
           updated_at = moment, row_version = row_version + 1
     WHERE order_id = pg_temp.order_id(n);
    INSERT INTO gateway.order_event (order_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.order_id(n), 5, 'CRYPTO_PURCHASED', 'CRYPTO_SENT', moment, 'CRYPTO_SENT');
END $$;

-- Passes when the database's own words for a refusal include the words given.
CREATE FUNCTION pg_temp.refused_because(message TEXT, words TEXT) RETURNS VOID LANGUAGE plpgsql AS $$
BEGIN
    IF position(words IN message) = 0 THEN
        RAISE EXCEPTION 'FAILED: refused, but not for this reason: "%" does not say "%"', message, words;
    END IF;
END $$;

DO $$ BEGIN PERFORM pg_temp.ready_order(n) FROM generate_series(1, 30) AS n; END $$;

DO $$
DECLARE
    refusal TEXT;
    current_status TEXT;
    due TIMESTAMPTZ;
BEGIN
    -- What the database knows.
    IF (SELECT format('%s:%s', data_type, is_nullable) FROM information_schema.columns
         WHERE table_schema = 'gateway' AND table_name = 'payment_order' AND column_name = 'settlement_due_at')
       IS DISTINCT FROM 'timestamp with time zone:YES' THEN
        RAISE EXCEPTION 'FAILED: the time an order falls due to be paid is not a nullable time with its zone';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_indexes
                    WHERE schemaname = 'gateway' AND tablename = 'payment_order' AND indexname = 'ix_payment_order_waiting_settlement'
                      AND indexdef LIKE '%(client_id, settlement_due_at)%' AND indexdef LIKE '%CRYPTO_PURCHASED%'
                      AND indexdef LIKE '%settlement_due_at IS NOT NULL%') THEN
        RAISE EXCEPTION 'FAILED: a merchant''s orders waiting for their settlement have no index of their own';
    END IF;
    RAISE NOTICE 'ok: an order has a nullable time it falls due to be paid, and the orders waiting for it are indexed';

    -- An order is bought with a time, and with none.
    PERFORM pg_temp.buy(1, '2026-11-25T18:00:00Z');
    PERFORM pg_temp.buy(2, '2026-11-24T12:02:00Z'); -- due the moment it is bought: paid at once
    PERFORM pg_temp.buy(3, NULL);                   -- as an order bought before this migration is
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    IF (SELECT array_agg(settlement_due_at ORDER BY order_id) FROM gateway.payment_order WHERE order_id IN (pg_temp.order_id(1), pg_temp.order_id(2), pg_temp.order_id(3)))
       IS DISTINCT FROM ARRAY['2026-11-25T18:00:00Z', '2026-11-24T12:02:00Z', NULL]::timestamptz[] THEN
        RAISE EXCEPTION 'FAILED: the times the orders fall due were not kept as given';
    END IF;
    RAISE NOTICE 'ok: an order is bought to fall due later, at once, or, as before this migration, with no time at all';

    -- The merchant is sent its crypto when it falls due, or after.
    PERFORM pg_temp.send(1, '2026-11-25T18:00:00Z'); -- the moment it falls due
    PERFORM pg_temp.send(2, '2026-11-24T12:02:00Z'); -- bought and sent in the same moment
    PERFORM pg_temp.send(3, '2026-11-24T12:02:01Z'); -- no time: sent whenever
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    PERFORM pg_temp.buy(4, '2026-11-25T18:00:00Z');
    PERFORM pg_temp.send(4, '2026-11-26T09:30:00Z'); -- late
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    RAISE NOTICE 'ok: the merchant is sent its crypto from the moment it falls due, and an order with no time is sent whenever';

    -- The orders go on to their ends with their times as they were.
    UPDATE gateway.payment_order SET status = 'COMPLETED', confirmations = 12, updated_at = '2026-11-25T18:20:00Z', row_version = row_version + 1
     WHERE order_id = pg_temp.order_id(1);
    INSERT INTO gateway.order_event (order_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.order_id(1), 6, 'CRYPTO_SENT', 'COMPLETED', '2026-11-25T18:20:00Z', 'CONFIRMED');
    UPDATE gateway.payment_order SET confirmations = 3, updated_at = '2026-11-25T18:21:00Z', row_version = row_version + 1
     WHERE order_id = pg_temp.order_id(2);
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    RAISE NOTICE 'ok: an order with a time is changed in every other way as before';

    -- The time never changes (OR003).
    BEGIN
        UPDATE gateway.payment_order SET settlement_due_at = '2026-11-26T18:00:00Z' WHERE order_id = pg_temp.order_id(1);
        RAISE EXCEPTION 'FAILED: the time an order falls due was put back';
    EXCEPTION WHEN SQLSTATE 'OR003' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'never changes');
    END;
    BEGIN
        UPDATE gateway.payment_order SET settlement_due_at = '2026-11-24T12:02:00Z' WHERE order_id = pg_temp.order_id(1);
        RAISE EXCEPTION 'FAILED: the time an order falls due was brought forward';
    EXCEPTION WHEN SQLSTATE 'OR003' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'never changes');
    END;
    BEGIN
        UPDATE gateway.payment_order SET settlement_due_at = '2026-11-25T18:00:01Z' WHERE order_id = pg_temp.order_id(1);
        RAISE EXCEPTION 'FAILED: the time an order falls due was moved by a second';
    EXCEPTION WHEN SQLSTATE 'OR003' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'never changes');
    END;
    BEGIN
        UPDATE gateway.payment_order SET settlement_due_at = NULL WHERE order_id = pg_temp.order_id(1);
        RAISE EXCEPTION 'FAILED: the time an order falls due was taken away';
    EXCEPTION WHEN SQLSTATE 'OR003' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'never changes');
    END;
    BEGIN
        UPDATE gateway.payment_order SET settlement_due_at = settlement_due_at, updated_at = '2026-11-25T19:00:00Z' WHERE order_id = pg_temp.order_id(1);
        RAISE NOTICE 'ok: a time that is written again as it is, is no change';
    EXCEPTION WHEN SQLSTATE 'OR003' THEN
        RAISE EXCEPTION 'FAILED: a time written again as it was was refused';
    END;
    RAISE NOTICE 'ok: the time an order falls due to be paid never changes, and is never taken away';

    -- The time is set when the crypto is bought, and then only (OR003).
    BEGIN
        UPDATE gateway.payment_order SET settlement_due_at = '2026-11-25T18:00:00Z' WHERE order_id = pg_temp.order_id(5); -- ready to settle
        RAISE EXCEPTION 'FAILED: an order that was not bought was given a time to fall due';
    EXCEPTION WHEN SQLSTATE 'OR003' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only when the crypto is bought');
    END;
    BEGIN
        UPDATE gateway.payment_order SET status = 'FAILED', settlement_due_at = '2026-11-25T18:00:00Z' WHERE order_id = pg_temp.order_id(5);
        RAISE EXCEPTION 'FAILED: an order that failed instead of being bought was given a time to fall due';
    EXCEPTION WHEN SQLSTATE 'OR003' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only when the crypto is bought');
    END;
    PERFORM pg_temp.buy(13, NULL); -- bought with no time, as an order was before this migration, and still waiting to be sent
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    BEGIN
        UPDATE gateway.payment_order SET settlement_due_at = '2026-11-25T18:00:00Z' WHERE order_id = pg_temp.order_id(13);
        RAISE EXCEPTION 'FAILED: an order bought with no time was given one afterwards';
    EXCEPTION WHEN SQLSTATE 'OR003' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only when the crypto is bought');
    END;
    BEGIN
        UPDATE gateway.payment_order SET status = 'CRYPTO_SENT', settlement_due_at = '2026-11-25T18:00:00Z' WHERE order_id = pg_temp.order_id(13);
        RAISE EXCEPTION 'FAILED: an order bought with no time was given one as its crypto was sent';
    EXCEPTION WHEN SQLSTATE 'OR003' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only when the crypto is bought');
    END;
    -- Only the one step that buys the crypto sets it: not a jump from ready to settle straight to sent, nor one from an earlier status.
    BEGIN
        UPDATE gateway.payment_order SET status = 'CRYPTO_SENT', settlement_due_at = '2026-11-25T18:00:00Z' WHERE order_id = pg_temp.order_id(14); -- ready to settle
        RAISE EXCEPTION 'FAILED: an order was given a time to fall due as it skipped from ready to settle to sent';
    EXCEPTION WHEN SQLSTATE 'OR003' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only when the crypto is bought');
    END;
    UPDATE gateway.payment_order SET status = 'FIAT_RECEIVED', row_version = row_version + 1 WHERE order_id = pg_temp.order_id(15);
    BEGIN
        UPDATE gateway.payment_order SET status = 'CRYPTO_PURCHASED', settlement_due_at = '2026-11-25T18:00:00Z' WHERE order_id = pg_temp.order_id(15);
        RAISE EXCEPTION 'FAILED: an order was given a time to fall due as it skipped from payment received to bought';
    EXCEPTION WHEN SQLSTATE 'OR003' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only when the crypto is bought');
    END;
    UPDATE gateway.payment_order SET status = 'READY_TO_SETTLE', row_version = row_version + 1 WHERE order_id = pg_temp.order_id(15); -- as it was
    RAISE NOTICE 'ok: the time an order falls due to be paid is set when the crypto is bought, and not before or after';

    -- The time and the history agree, when the transaction ends (OR004).
    PERFORM pg_temp.buy(6, '2026-11-25T18:00:00Z');
    SET CONSTRAINTS ALL IMMEDIATE; -- bought as it should be: that is checked and found right, so only the next change is left to check
    SET CONSTRAINTS ALL DEFERRED;
    BEGIN
        UPDATE gateway.payment_order SET status = 'CRYPTO_PURCHASED', settlement_due_at = '2026-11-25T18:00:00Z' WHERE order_id = pg_temp.order_id(7);
        SET CONSTRAINTS ALL IMMEDIATE;
        RAISE EXCEPTION 'FAILED: an order with a time to fall due was kept although its history shows no purchase';
    EXCEPTION WHEN SQLSTATE 'OR004' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'shows no purchase');
    END;
    SET CONSTRAINTS ALL DEFERRED;
    BEGIN
        INSERT INTO gateway.quote (
            quote_id, client_id, source_asset_key, source_amount, service_fee, net_source_amount,
            destination_asset_key, gross_destination_amount, network_fee, destination_amount,
            market_rate, customer_rate, pivot_asset_key, pivot_amount, price_path, pricing_policy_version, created_at, expires_at)
        VALUES ('70000000-0000-0000-0027-000000000099', 'client-027', 'INR', 10000, 150, 9850, 'USDC@ethereum', 115.64885, 1.5, 114.14885, 0.0118, 0.011741, 'USD', 118,
                '[]', 'test', '2026-11-24T12:00:00Z', '2026-11-24T12:01:00Z');
        INSERT INTO gateway.payment_order (
            order_id, client_id, customer_id, quote_id, destination_address, status, payment_deadline, created_at, updated_at, settlement_due_at)
        VALUES (pg_temp.order_id(99), 'client-027', 'cust_verified', '70000000-0000-0000-0027-000000000099',
                '0x1111111111111111111111111111111111111111', 'AWAITING_FIAT_PAYMENT', '2026-11-24T12:15:00Z',
                '2026-11-24T12:00:30Z', '2026-11-24T12:00:30Z', '2026-11-25T18:00:00Z');
        INSERT INTO gateway.order_event (order_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.order_id(99), 1, NULL, 'AWAITING_FIAT_PAYMENT', '2026-11-24T12:00:30Z', 'ORDER_CREATED');
        SET CONSTRAINTS ALL IMMEDIATE;
        RAISE EXCEPTION 'FAILED: an order was created with a time to fall due, before it was bought';
    EXCEPTION WHEN SQLSTATE 'OR004' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'shows no purchase');
    END;
    SET CONSTRAINTS ALL DEFERRED;
    BEGIN
        PERFORM pg_temp.buy(8, '2026-11-24T12:01:59Z'); -- bought at 12:02:00, due a second before
        SET CONSTRAINTS ALL IMMEDIATE;
        RAISE EXCEPTION 'FAILED: an order fell due before its crypto was bought';
    EXCEPTION WHEN SQLSTATE 'OR004' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'before the crypto was bought');
    END;
    SET CONSTRAINTS ALL DEFERRED;
    BEGIN
        PERFORM pg_temp.buy(8, '2026-11-24T12:01:59.999999Z', '2026-11-24T12:02:00Z'); -- a microsecond before is before
        SET CONSTRAINTS ALL IMMEDIATE;
        RAISE EXCEPTION 'FAILED: an order fell due a microsecond before its crypto was bought';
    EXCEPTION WHEN SQLSTATE 'OR004' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'before the crypto was bought');
    END;
    SET CONSTRAINTS ALL DEFERRED;
    RAISE NOTICE 'ok: the time an order falls due is kept only when its history shows the purchase, and is not before it';

    -- The merchant is sent its crypto no earlier than it falls due (OR005). The step is refused at once, not at the end.
    PERFORM pg_temp.buy(9, '2026-11-25T18:00:00Z');
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    BEGIN
        PERFORM pg_temp.send(9, '2026-11-25T17:59:59Z');
        RAISE EXCEPTION 'FAILED: the merchant was sent its crypto a second before it fell due';
    EXCEPTION WHEN SQLSTATE 'OR005' THEN
        NULL;
    END;
    BEGIN
        PERFORM pg_temp.send(9, '2026-11-25T17:59:59.999999Z');
        RAISE EXCEPTION 'FAILED: the merchant was sent its crypto a microsecond before it fell due';
    EXCEPTION WHEN SQLSTATE 'OR005' THEN
        NULL;
    END;
    BEGIN
        PERFORM pg_temp.send(9, '2026-11-24T12:02:01Z'); -- the day it was bought, a day before it falls due
        RAISE EXCEPTION 'FAILED: the merchant was sent its crypto the day it was bought, a day before it fell due';
    EXCEPTION WHEN SQLSTATE 'OR005' THEN
        RAISE NOTICE 'ok: the merchant is never sent its crypto before it falls due';
    END;
    SELECT status INTO current_status FROM gateway.payment_order WHERE order_id = pg_temp.order_id(9);
    IF current_status <> 'CRYPTO_PURCHASED' OR (SELECT count(*) FROM gateway.order_event WHERE order_id = pg_temp.order_id(9)) <> 4 THEN
        RAISE EXCEPTION 'FAILED: a refused step left the order or its history changed (%)', current_status;
    END IF;
    PERFORM pg_temp.send(9, '2026-11-25T18:00:00Z');
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    RAISE NOTICE 'ok: a refused step leaves the order as it was, and the step is taken when it is due';

    -- An order with no time is not held back, however early it is sent, and a time on one order is not another's.
    PERFORM pg_temp.buy(10, NULL, '2026-11-24T12:02:00Z');
    PERFORM pg_temp.send(10, '2026-11-24T12:02:00Z');
    PERFORM pg_temp.buy(11, '2030-01-01T00:00:00Z');
    PERFORM pg_temp.buy(12, NULL);
    PERFORM pg_temp.send(12, '2026-11-24T12:03:00Z'); -- another order waits until 2030; this one has no time
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    SELECT settlement_due_at INTO due FROM gateway.payment_order WHERE order_id = pg_temp.order_id(11);
    IF due <> '2030-01-01T00:00:00Z' THEN
        RAISE EXCEPTION 'FAILED: another order''s time changed';
    END IF;
    RAISE NOTICE 'ok: each order waits for its own time';

    -- Nothing is left to check at the end.
    SET CONSTRAINTS ALL IMMEDIATE;
END $$;

ROLLBACK;
