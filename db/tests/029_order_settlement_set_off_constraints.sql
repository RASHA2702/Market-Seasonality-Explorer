-- Constraint tests for 029_order_settlement_set_off. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/029_order_settlement_set_off_constraints.sql
--
-- Two guards, one error code each: OR009 (what is taken out of a settlement for what the merchant owes is written once, while the
-- order waits to be sent, in the order's own assets and never more than the merchant would be sent) and OR010 (an order is sent only
-- after its set-off is decided, for exactly what is left, and is completed without a send only when the set-off took everything,
-- and not before the merchant fell due). Every refusal below is checked for its own code and its own words, so that a case cannot
-- pass because some other guard refused it.

BEGIN;

INSERT INTO gateway.asset (asset_key, kind, code, network, scale, network_fee_asset_key, name) VALUES
    ('INR', 'FIAT', 'INR', NULL, 2, NULL, 'Indian Rupee'),
    ('USD', 'FIAT', 'USD', NULL, 2, NULL, 'US Dollar'),
    ('ETH@ethereum', 'CRYPTO', 'ETH', 'ethereum', 18, 'ETH@ethereum', 'Ether'),
    ('USDC@ethereum', 'CRYPTO', 'USDC', 'ethereum', 6, 'ETH@ethereum', 'USD Coin on Ethereum')
ON CONFLICT (asset_key) DO NOTHING;
INSERT INTO gateway.api_client (client_id, display_name, key_sha256) VALUES
    ('client-029', 'Test client', repeat('9', 64));

CREATE FUNCTION pg_temp.order_id(n INT) RETURNS UUID LANGUAGE sql AS $$
    SELECT ('80000000-0000-0000-0029-' || lpad(n::text, 12, '0'))::uuid;
$$;

-- Order n of client-029, with its quote (₹10,000 at 0.0118 USDC per rupee: 114.14885 USDC to send after a 1.5 USDC network fee),
-- bought at 12:02:00 and falling due to be paid at 18:00:00 the next day. It waits to be sent, with no set-off yet. With bought
-- FALSE it is still ready to settle: the crypto is not bought yet. The settlement is the amount given (114.14885 USDC unless said).
CREATE FUNCTION pg_temp.waiting_order(n INT, bought BOOLEAN DEFAULT TRUE, settlement NUMERIC DEFAULT 114.14885)
RETURNS UUID LANGUAGE plpgsql AS $$
DECLARE
    quote_id UUID := ('70000000-0000-0000-0029-' || lpad(n::text, 12, '0'))::uuid;
    the_order UUID := pg_temp.order_id(n);
BEGIN
    INSERT INTO gateway.quote (
        quote_id, client_id, source_asset_key, source_amount, service_fee, net_source_amount,
        destination_asset_key, gross_destination_amount, network_fee, destination_amount,
        market_rate, customer_rate, pivot_asset_key, pivot_amount, price_path, pricing_policy_version, created_at, expires_at)
    VALUES (quote_id, 'client-029', 'INR', 10000, 150, 9850, 'USDC@ethereum', settlement + 1.5, 1.5, settlement, 0.0118, 0.011741, 'USD', 118,
            '[]', 'test', '2026-11-24T12:00:00Z', '2026-11-24T12:01:00Z');
    INSERT INTO gateway.payment_order (
        order_id, client_id, customer_id, quote_id, destination_address, status, payment_deadline, created_at, updated_at)
    VALUES (the_order, 'client-029', 'cust_verified', quote_id, '0x1111111111111111111111111111111111111111', 'READY_TO_SETTLE',
            '2026-11-24T12:15:00Z', '2026-11-24T12:00:30Z', '2026-11-24T12:01:05Z');
    INSERT INTO gateway.order_event (order_id, sequence, from_status, to_status, occurred_at, reason) VALUES
        (the_order, 1, NULL, 'AWAITING_FIAT_PAYMENT', '2026-11-24T12:00:30Z', 'ORDER_CREATED'),
        (the_order, 2, 'AWAITING_FIAT_PAYMENT', 'FIAT_RECEIVED', '2026-11-24T12:01:00Z', 'FIAT_CAPTURED'),
        (the_order, 3, 'FIAT_RECEIVED', 'READY_TO_SETTLE', '2026-11-24T12:01:05Z', 'SCREENING_APPROVED');
    IF bought THEN
        UPDATE gateway.payment_order
           SET status = 'CRYPTO_PURCHASED', settlement_due_at = '2026-11-25T18:00:00Z', updated_at = '2026-11-24T12:02:00Z',
               row_version = row_version + 1
         WHERE order_id = the_order;
        INSERT INTO gateway.order_event (order_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (the_order, 4, 'READY_TO_SETTLE', 'CRYPTO_PURCHASED', '2026-11-24T12:02:00Z', 'CRYPTO_PURCHASED');
    END IF;
    RETURN the_order;
END $$;

-- A set-off as the store writes it: what was repaid and what was taken, each an asset and an amount.
CREATE FUNCTION pg_temp.set_off(repaid TEXT, taken TEXT, repaid_asset TEXT DEFAULT 'INR', taken_asset TEXT DEFAULT 'USDC@ethereum')
RETURNS JSONB LANGUAGE sql AS $$
    SELECT jsonb_build_object(
        'repaid', jsonb_build_object('asset', repaid_asset, 'amount', repaid),
        'taken', jsonb_build_object('asset', taken_asset, 'amount', taken),
        'rate', '0.0118',
        'decidedAt', '2026-11-25T18:00:00Z');
$$;

-- The set-off is decided for order n, as the store saves it: the row only, the order still waiting to be sent.
CREATE FUNCTION pg_temp.decide(n INT, decided JSONB) RETURNS VOID LANGUAGE plpgsql AS $$
BEGIN
    UPDATE gateway.payment_order SET set_off = decided, row_version = row_version + 1 WHERE order_id = pg_temp.order_id(n);
END $$;

-- The rest is sent at the moment given, as the store saves it: the row, then the new event.
CREATE FUNCTION pg_temp.send(n INT, amount TEXT, moment TIMESTAMPTZ DEFAULT '2026-11-25T18:00:00Z') RETURNS VOID LANGUAGE plpgsql AS $$
BEGIN
    UPDATE gateway.payment_order
       SET status = 'CRYPTO_SENT', transaction_hash = '0x' || repeat('b', 62) || lpad(n::text, 2, '0'),
           transfer = jsonb_build_object('amount', jsonb_build_object('asset', 'USDC@ethereum', 'amount', amount)),
           updated_at = moment, row_version = row_version + 1
     WHERE order_id = pg_temp.order_id(n);
    INSERT INTO gateway.order_event (order_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.order_id(n), 5, 'CRYPTO_PURCHASED', 'CRYPTO_SENT', moment, 'CRYPTO_BROADCAST');
END $$;

-- A settlement taken whole closes the order at the moment given, with its set-off saved in the same step, as the store saves it.
CREATE FUNCTION pg_temp.close(n INT, decided JSONB, moment TIMESTAMPTZ DEFAULT '2026-11-25T18:00:00Z') RETURNS VOID LANGUAGE plpgsql AS $$
BEGIN
    UPDATE gateway.payment_order
       SET status = 'COMPLETED', set_off = decided, updated_at = moment, row_version = row_version + 1
     WHERE order_id = pg_temp.order_id(n);
    INSERT INTO gateway.order_event (order_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.order_id(n), 5, 'CRYPTO_PURCHASED', 'COMPLETED', moment, 'SETTLED_BY_SET_OFF');
END $$;

-- Passes when the database's own words for a refusal include the words given.
CREATE FUNCTION pg_temp.refused_because(message TEXT, words TEXT) RETURNS VOID LANGUAGE plpgsql AS $$
BEGIN
    IF position(words IN message) = 0 THEN
        RAISE EXCEPTION 'FAILED: refused, but not for this reason: "%" does not say "%"', message, words;
    END IF;
END $$;

DO $$ BEGIN PERFORM pg_temp.waiting_order(n) FROM generate_series(1, 30) AS n; END $$;
SET CONSTRAINTS ALL IMMEDIATE;
SET CONSTRAINTS ALL DEFERRED;

DO $$
DECLARE
    refusal TEXT;
    current_status TEXT;
    constraint_name TEXT;
BEGIN
    -- What the database knows.
    IF (SELECT format('%s:%s', data_type, is_nullable) FROM information_schema.columns
         WHERE table_schema = 'gateway' AND table_name = 'payment_order' AND column_name = 'set_off')
       IS DISTINCT FROM 'jsonb:YES' THEN
        RAISE EXCEPTION 'FAILED: an order''s set-off is not a nullable JSON document';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM gateway.order_transition WHERE from_status = 'CRYPTO_PURCHASED' AND to_status = 'COMPLETED') THEN
        RAISE EXCEPTION 'FAILED: an order taken whole for what its merchant owed cannot be completed without a send';
    END IF;
    RAISE NOTICE 'ok: an order has a nullable set-off, and may be completed without a send';

    -- The ordinary cases: nothing taken, part taken, all taken.
    PERFORM pg_temp.decide(1, pg_temp.set_off('0', '0'));
    PERFORM pg_temp.send(1, '114.14885');
    PERFORM pg_temp.decide(2, pg_temp.set_off('5000.00', '59'));
    PERFORM pg_temp.send(2, '55.14885');
    PERFORM pg_temp.close(3, pg_temp.set_off('9673.63', '114.14885'));
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    IF (SELECT array_agg(status ORDER BY order_id) FROM gateway.payment_order WHERE order_id IN (pg_temp.order_id(1), pg_temp.order_id(2), pg_temp.order_id(3)))
       IS DISTINCT FROM ARRAY['CRYPTO_SENT', 'CRYPTO_SENT', 'COMPLETED'] THEN
        RAISE EXCEPTION 'FAILED: the orders did not reach the states their set-offs lead to';
    END IF;
    RAISE NOTICE 'ok: a settlement is sent whole, sent less what was taken, or closed without a send when all of it was taken';

    -- A set-off is not decided when an order is made (OR009).
    BEGIN
        INSERT INTO gateway.payment_order (
            order_id, client_id, customer_id, quote_id, destination_address, status, payment_deadline, created_at, updated_at, set_off)
        SELECT pg_temp.order_id(99), 'client-029', 'cust_verified', quote_id, destination_address, 'AWAITING_FIAT_PAYMENT',
               payment_deadline, created_at, updated_at, pg_temp.set_off('0', '0')
          FROM gateway.payment_order WHERE order_id = pg_temp.order_id(30);
        RAISE EXCEPTION 'FAILED: an order was made with a set-off already decided';
    EXCEPTION WHEN SQLSTATE 'OR009' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'not when the order is made');
    END;

    -- Nor before the crypto is bought, nor after it is sent (OR009).
    BEGIN
        UPDATE gateway.payment_order SET status = 'READY_TO_SETTLE', set_off = pg_temp.set_off('0', '0') WHERE order_id = pg_temp.order_id(4);
        RAISE EXCEPTION 'FAILED: a set-off was decided for an order not waiting to be sent';
    EXCEPTION WHEN SQLSTATE 'OR009' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only while the order waits to be sent');
    END;
    -- Nor in the very step that buys the crypto or sends it: the set-off is decided in a step of its own, while the order waits.
    PERFORM pg_temp.waiting_order(31, FALSE);
    BEGIN
        UPDATE gateway.payment_order
           SET status = 'CRYPTO_PURCHASED', settlement_due_at = '2026-11-25T18:00:00Z', set_off = pg_temp.set_off('0', '0'),
               updated_at = '2026-11-24T12:02:00Z', row_version = row_version + 1
         WHERE order_id = pg_temp.order_id(31);
        RAISE EXCEPTION 'FAILED: a set-off was decided in the same step as the purchase';
    EXCEPTION WHEN SQLSTATE 'OR009' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only while the order waits to be sent');
    END;
    BEGIN
        UPDATE gateway.payment_order
           SET status = 'CRYPTO_SENT', set_off = pg_temp.set_off('0', '0'), transaction_hash = '0x' || repeat('b', 62) || '04',
               transfer = jsonb_build_object('amount', jsonb_build_object('asset', 'USDC@ethereum', 'amount', '114.14885')),
               updated_at = '2026-11-25T18:00:00Z', row_version = row_version + 1
         WHERE order_id = pg_temp.order_id(4);
        RAISE EXCEPTION 'FAILED: a set-off was decided in the same step as the send';
    EXCEPTION WHEN SQLSTATE 'OR009' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only while the order waits to be sent');
    END;
    PERFORM pg_temp.decide(5, pg_temp.set_off('0', '0'));
    PERFORM pg_temp.send(5, '114.14885');
    BEGIN
        UPDATE gateway.payment_order SET set_off = NULL WHERE order_id = pg_temp.order_id(5);
        RAISE EXCEPTION 'FAILED: a set-off was taken off a sent order';
    EXCEPTION WHEN SQLSTATE 'OR009' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'never changes');
    END;
    RAISE NOTICE 'ok: a set-off is decided only while the order waits to be sent';

    -- Once written it never changes (OR009).
    PERFORM pg_temp.decide(6, pg_temp.set_off('1000.00', '11.8'));
    BEGIN
        PERFORM pg_temp.decide(6, pg_temp.set_off('2000.00', '23.6'));
        RAISE EXCEPTION 'FAILED: a set-off was changed';
    EXCEPTION WHEN SQLSTATE 'OR009' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'never changes');
    END;
    BEGIN
        PERFORM pg_temp.decide(6, NULL);
        RAISE EXCEPTION 'FAILED: a set-off was taken off';
    EXCEPTION WHEN SQLSTATE 'OR009' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'never changes');
    END;
    RAISE NOTICE 'ok: what was taken out of a settlement never changes once written';

    -- In the order's own assets (OR009).
    BEGIN
        PERFORM pg_temp.decide(7, pg_temp.set_off('100.00', '1.18', 'USD'));
        RAISE EXCEPTION 'FAILED: a set-off repaid a debt in a currency the customer did not pay';
    EXCEPTION WHEN SQLSTATE 'OR009' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'in the currency the customer paid');
    END;
    BEGIN
        PERFORM pg_temp.decide(7, pg_temp.set_off('100.00', '0.0005', 'INR', 'ETH@ethereum'));
        RAISE EXCEPTION 'FAILED: a set-off took an asset the settlement is not in';
    EXCEPTION WHEN SQLSTATE 'OR009' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'settlement''s own asset');
    END;
    BEGIN
        PERFORM pg_temp.decide(7, jsonb_set(pg_temp.set_off('100.00', '1.18'), '{repaid}', '{"amount": "100.00"}'));
        RAISE EXCEPTION 'FAILED: a set-off repaid a debt in no currency at all';
    EXCEPTION WHEN SQLSTATE 'OR009' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'in the currency the customer paid');
    END;
    BEGIN
        PERFORM pg_temp.decide(7, jsonb_set(pg_temp.set_off('100.00', '1.18'), '{taken}', '{"amount": "1.18"}'));
        RAISE EXCEPTION 'FAILED: a set-off took crypto of no kind';
    EXCEPTION WHEN SQLSTATE 'OR009' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'settlement''s own asset');
    END;
    RAISE NOTICE 'ok: a set-off repays a debt in the currency the customer paid with the settlement''s own asset';

    -- Both amounts or neither, never negative, and never more than the merchant would be sent (OR009).
    BEGIN
        PERFORM pg_temp.decide(8, pg_temp.set_off('100.00', '0'));
        RAISE EXCEPTION 'FAILED: a debt was repaid with nothing taken';
    EXCEPTION WHEN SQLSTATE 'OR009' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'or does neither');
    END;
    BEGIN
        PERFORM pg_temp.decide(8, pg_temp.set_off('0', '1.18'));
        RAISE EXCEPTION 'FAILED: crypto was taken for no debt';
    EXCEPTION WHEN SQLSTATE 'OR009' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'or does neither');
    END;
    BEGIN
        PERFORM pg_temp.decide(8, pg_temp.set_off('-100.00', '-1.18'));
        RAISE EXCEPTION 'FAILED: a set-off gave the merchant money';
    EXCEPTION WHEN SQLSTATE 'OR009' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'or does neither');
    END;
    BEGIN
        PERFORM pg_temp.decide(8, pg_temp.set_off('-100.00', '0'));
        RAISE EXCEPTION 'FAILED: a set-off repaid less than nothing';
    EXCEPTION WHEN SQLSTATE 'OR009' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'or does neither');
    END;
    BEGIN
        PERFORM pg_temp.decide(8, pg_temp.set_off('0', '-1.18'));
        RAISE EXCEPTION 'FAILED: a set-off took less than nothing';
    EXCEPTION WHEN SQLSTATE 'OR009' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'or does neither');
    END;
    BEGIN
        PERFORM pg_temp.decide(8, pg_temp.set_off('9673.64', '114.148851'));
        RAISE EXCEPTION 'FAILED: a set-off took more than the merchant would be sent';
    EXCEPTION WHEN SQLSTATE 'OR009' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'would be sent only');
    END;
    PERFORM pg_temp.waiting_order(33, TRUE, 10); -- an order of its own, with a settlement of 10 USDC: its quote's, not another order's
    BEGIN
        PERFORM pg_temp.decide(33, pg_temp.set_off('932.20', '11'));
        RAISE EXCEPTION 'FAILED: a set-off took more than this order''s own settlement';
    EXCEPTION WHEN SQLSTATE 'OR009' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'would be sent only 10');
    END;
    PERFORM pg_temp.decide(33, pg_temp.set_off('847.46', '10'));
    RAISE NOTICE 'ok: a set-off takes and repays together, never a negative amount, and never more than the merchant would be sent';

    -- In the shape the store writes it (the column's own check).
    BEGIN
        PERFORM pg_temp.decide(9, jsonb_set(pg_temp.set_off('0', '0'), '{decidedAt}', '0'));
        RAISE EXCEPTION 'FAILED: a set-off with no time it was decided was kept';
    EXCEPTION WHEN check_violation THEN
        NULL;
    END;
    BEGIN
        PERFORM pg_temp.decide(9, pg_temp.set_off('0', '0') - 'rate');
        RAISE EXCEPTION 'FAILED: a set-off with no rate was kept';
    EXCEPTION WHEN check_violation THEN
        NULL;
    END;
    -- The check also stands for what was repaid and what was taken, which the guard above would refuse first: so it is proved
    -- here with the guard stepped outside of, as for a row the guard never saw.
    SET LOCAL session_replication_role = replica;
    BEGIN
        PERFORM pg_temp.decide(9, pg_temp.set_off('0', '0') - 'repaid');
        RAISE EXCEPTION 'FAILED: a set-off with no debt repaid was kept';
    EXCEPTION WHEN check_violation THEN
        GET STACKED DIAGNOSTICS constraint_name = CONSTRAINT_NAME;
        IF constraint_name IS DISTINCT FROM 'ck_payment_order_set_off_shape' THEN
            RAISE EXCEPTION 'FAILED: refused, but by % and not by the check on the set-off''s shape', constraint_name;
        END IF;
    END;
    BEGIN
        PERFORM pg_temp.decide(9, pg_temp.set_off('0', '0') - 'taken');
        RAISE EXCEPTION 'FAILED: a set-off with no crypto taken was kept';
    EXCEPTION WHEN check_violation THEN
        GET STACKED DIAGNOSTICS constraint_name = CONSTRAINT_NAME;
        IF constraint_name IS DISTINCT FROM 'ck_payment_order_set_off_shape' THEN
            RAISE EXCEPTION 'FAILED: refused, but by % and not by the check on the set-off''s shape', constraint_name;
        END IF;
    END;
    SET LOCAL session_replication_role = origin;
    RAISE NOTICE 'ok: a set-off is kept only in the shape the store writes';

    -- An order is not sent before its set-off is decided (OR010), and then only what is left (OR010).
    BEGIN
        PERFORM pg_temp.send(10, '114.14885');
        RAISE EXCEPTION 'FAILED: an order was sent before what its merchant owed was decided';
    EXCEPTION WHEN SQLSTATE 'OR010' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'decided before its settlement is sent');
    END;
    PERFORM pg_temp.decide(10, pg_temp.set_off('5000.00', '59'));
    BEGIN
        PERFORM pg_temp.send(10, '114.14885');
        RAISE EXCEPTION 'FAILED: an order was sent whole after part of it was taken';
    EXCEPTION WHEN SQLSTATE 'OR010' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'what is left after the set-off');
    END;
    BEGIN
        PERFORM pg_temp.send(10, '55.148849');
        RAISE EXCEPTION 'FAILED: an order was sent less than what is left after the set-off';
    EXCEPTION WHEN SQLSTATE 'OR010' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'what is left after the set-off');
    END;
    BEGIN
        UPDATE gateway.payment_order SET status = 'CRYPTO_SENT', updated_at = '2026-11-25T18:00:00Z', row_version = row_version + 1
         WHERE order_id = pg_temp.order_id(10);
        INSERT INTO gateway.order_event (order_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.order_id(10), 5, 'CRYPTO_PURCHASED', 'CRYPTO_SENT', '2026-11-25T18:00:00Z', 'CRYPTO_BROADCAST');
        RAISE EXCEPTION 'FAILED: an order was sent with no transfer recorded';
    EXCEPTION WHEN SQLSTATE 'OR010' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'what is left after the set-off');
    END;
    SELECT status INTO current_status FROM gateway.payment_order WHERE order_id = pg_temp.order_id(10);
    IF current_status <> 'CRYPTO_PURCHASED' OR (SELECT count(*) FROM gateway.order_event WHERE order_id = pg_temp.order_id(10)) <> 4 THEN
        RAISE EXCEPTION 'FAILED: a refused send left the order or its history changed (%)', current_status;
    END IF;
    PERFORM pg_temp.send(10, '55.14885');
    BEGIN
        PERFORM pg_temp.send(12, '114.14885', '2026-11-25T17:59:59.999999Z'); -- no set-off decided either: the time is what is refused first
        RAISE EXCEPTION 'FAILED: an order was sent a microsecond before its merchant fell due';
    EXCEPTION WHEN SQLSTATE 'OR005' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'before its merchant falls due');
    END;
    RAISE NOTICE 'ok: an order is sent only once its set-off is decided, and then only what is left';

    -- An order is completed without a send only when all of it was taken (OR010), and not before it falls due (OR010).
    BEGIN
        PERFORM pg_temp.close(11, pg_temp.set_off('5000.00', '59'));
        RAISE EXCEPTION 'FAILED: an order was completed without a send though only part of it was taken';
    EXCEPTION WHEN SQLSTATE 'OR010' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only when its whole settlement was taken');
    END;
    BEGIN
        PERFORM pg_temp.close(11, NULL);
        RAISE EXCEPTION 'FAILED: an order was completed without a send or a set-off';
    EXCEPTION WHEN SQLSTATE 'OR010' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'decided before its settlement is sent or closed');
    END;
    BEGIN
        PERFORM pg_temp.close(11, pg_temp.set_off('9673.63', '114.14885'), '2026-11-25T17:59:59.999999Z');
        RAISE EXCEPTION 'FAILED: an order was closed a microsecond before its merchant fell due';
    EXCEPTION WHEN SQLSTATE 'OR010' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'before its merchant falls due');
    END;
    BEGIN
        UPDATE gateway.payment_order
           SET status = 'COMPLETED', set_off = pg_temp.set_off('9673.63', '114.14885'),
               transfer = jsonb_build_object('amount', jsonb_build_object('asset', 'USDC@ethereum', 'amount', '0')),
               updated_at = '2026-11-25T18:00:00Z', row_version = row_version + 1
         WHERE order_id = pg_temp.order_id(13);
        INSERT INTO gateway.order_event (order_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.order_id(13), 5, 'CRYPTO_PURCHASED', 'COMPLETED', '2026-11-25T18:00:00Z', 'SETTLED_BY_SET_OFF');
        RAISE EXCEPTION 'FAILED: an order was completed without a send though a transfer was recorded';
    EXCEPTION WHEN SQLSTATE 'OR010' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only when its whole settlement was taken');
    END;
    PERFORM pg_temp.close(11, pg_temp.set_off('9673.63', '114.14885'));
    RAISE NOTICE 'ok: an order is completed without a send only when all of it was taken, and not before it falls due';

    -- A closed order goes no further.
    BEGIN
        INSERT INTO gateway.order_event (order_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.order_id(11), 6, 'COMPLETED', 'CRYPTO_SENT', '2026-11-25T18:01:00Z', 'CRYPTO_BROADCAST');
        RAISE EXCEPTION 'FAILED: a closed order was sent afterwards';
    EXCEPTION WHEN foreign_key_violation THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'fk_order_event_transition'); -- refused as a move the state machine does not allow
        RAISE NOTICE 'ok: an order closed by its set-off is never sent afterwards';
    END;

    -- Nothing is left to check at the end.
    SET CONSTRAINTS ALL IMMEDIATE;
END $$;

ROLLBACK;
