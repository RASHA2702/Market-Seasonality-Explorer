-- Constraint tests for 030_crypto_payment_settlement_set_off. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/030_crypto_payment_settlement_set_off_constraints.sql
--
-- Two guards, one error code each: OR011 (what is taken out of a settlement for what the merchant owes is written once, while the
-- payment is ready to settle, in the payment's own assets and never more than the merchant would be sent) and OR012 (a payment is
-- sent only after its set-off is decided, for exactly what is left, and is completed without a send only when the set-off took
-- everything, and not before the merchant fell due), and a check that only a payment settled in the stablecoin has a set-off. Every
-- refusal below is checked for its own code and its own words, so that a case cannot pass because some other guard refused it.

BEGIN;

INSERT INTO gateway.asset (asset_key, kind, code, network, scale, network_fee_asset_key, name) VALUES
    ('INR', 'FIAT', 'INR', NULL, 2, NULL, 'Indian Rupee'),
    ('USD', 'FIAT', 'USD', NULL, 2, NULL, 'US Dollar'),
    ('ETH@ethereum', 'CRYPTO', 'ETH', 'ethereum', 18, 'ETH@ethereum', 'Ether'),
    ('USDC@ethereum', 'CRYPTO', 'USDC', 'ethereum', 6, 'ETH@ethereum', 'USD Coin on Ethereum')
ON CONFLICT (asset_key) DO NOTHING;
INSERT INTO gateway.api_client (client_id, display_name, key_sha256) VALUES
    ('client-030', 'Test client', repeat('3', 64));
INSERT INTO gateway.merchant_payouts (client_id) VALUES ('client-030');
INSERT INTO gateway.payout_destination (
    destination_id, client_id, kind, provider, reference, display, holder_name, name_match, risk, status, registered_at, usable_from)
VALUES ('d0300000-0000-0000-0000-000000000001', 'client-030', 'BANK_ACCOUNT', 'test-partner', 'bnf_030', 'Test Bank XXXX0030', 'Test client', 'MATCHED', 'LOW',
        'APPROVED', '2026-11-23T00:00:00Z', '2026-11-23T12:00:00Z');

CREATE FUNCTION pg_temp.payment_id(n INT) RETURNS UUID LANGUAGE sql AS $$
    SELECT ('a3000000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid;
$$;

-- The history of a payment that has been approved (created 12:00:00, deposit seen 12:01:00, confirmed 12:02:00, approved 12:02:05),
-- as far as "through" of its events.
CREATE FUNCTION pg_temp.history(the_payment UUID, through INT) RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    steps TEXT[][] := ARRAY[
        ['AWAITING_DEPOSIT', '2026-11-24T12:00:00Z', 'PAYMENT_CREATED'],
        ['CONFIRMING',       '2026-11-24T12:01:00Z', 'DEPOSIT_SEEN'],
        ['RECEIVED',         '2026-11-24T12:02:00Z', 'DEPOSIT_CONFIRMED'],
        ['READY_TO_SETTLE',  '2026-11-24T12:02:05Z', 'COMPLIANCE_APPROVED']];
    step INT;
BEGIN
    FOR step IN 1 .. through LOOP
        INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (the_payment, step, CASE WHEN step = 1 THEN NULL ELSE steps[step - 1][1] END, steps[step][1], steps[step][2]::timestamptz, steps[step][3]);
    END LOOP;
END $$;

-- Payment n of client-030, paid in 118 USDC for a price of ₹10,000 and settled in the stablecoin (118 = 1.77 fee + 0.3186 GST + 1.5
-- network fee + 114.4114 to the merchant). By default it stands as the gateway leaves it once its merchant's day has been fixed: ready
-- to settle, with the history that says so, falling due to be paid at 18:00:00 the next day, and with no set-off yet. With a shorter
-- history ("through") it has the history of a payment that has not got that far, and then has no day yet either.
CREATE FUNCTION pg_temp.payment(
    n INT, through INT DEFAULT 4, status TEXT DEFAULT 'READY_TO_SETTLE', due TIMESTAMPTZ DEFAULT '2026-11-25T18:00:00Z') RETURNS UUID LANGUAGE plpgsql AS $$
DECLARE
    the_payment UUID := pg_temp.payment_id(n);
BEGIN
    INSERT INTO gateway.crypto_payment (
        payment_id, client_id, customer_id, merchant_address, status,
        price_asset_key, price_amount, pay_asset_key, pay_amount, market_rate,
        settlement_kind, service_fee, gst_amount, network_fee, settlement_amount, pivot_amount, pivot_asset_key,
        price_path, pricing_policy_version, quote_created_at, pay_by, created_at, updated_at, settlement_due_at)
    VALUES (
        the_payment, 'client-030', 'cust_verified', '0x1111111111111111111111111111111111111111', status,
        'INR', 10000, 'USDC@ethereum', 118, 0.0118,
        'STABLECOIN', 1.77, 0.3186, 1.5, 114.4114, 118, 'USD',
        '[]', 'test', '2026-11-24T12:00:00Z', '2026-11-24T12:30:00Z', '2026-11-24T12:00:00Z', '2026-11-24T12:02:05Z', due);
    PERFORM pg_temp.history(the_payment, through);
    RETURN the_payment;
END $$;

-- A payment paid out in rupees (10,000 = 50 spread + 150 fee + 27 GST + 5 payout charge + 9,768 to the merchant), approved and
-- ready to settle: it is sold and paid out, and has no day to fall due.
CREATE FUNCTION pg_temp.rupee_payment(n INT) RETURNS UUID LANGUAGE plpgsql AS $$
DECLARE
    the_payment UUID := pg_temp.payment_id(n);
BEGIN
    INSERT INTO gateway.crypto_payment (
        payment_id, client_id, customer_id, merchant_address, status,
        price_asset_key, price_amount, pay_asset_key, pay_amount, market_rate,
        settlement_kind, service_fee, gst_amount, network_fee, settlement_amount, spread, payout_fee, payout_rail, payout_destination_id,
        pivot_amount, pivot_asset_key, price_path, pricing_policy_version, quote_created_at, pay_by, created_at, updated_at)
    VALUES (
        the_payment, 'client-030', 'cust_verified', '', 'READY_TO_SETTLE',
        'INR', 10000, 'USDC@ethereum', 118, 0.0118,
        'RUPEES', 150, 27, 0, 9768, 50, 5, 'IMPS', 'd0300000-0000-0000-0000-000000000001',
        118, 'USD', '[]', 'test', '2026-11-24T12:00:00Z', '2026-11-24T12:30:00Z', '2026-11-24T12:00:00Z', '2026-11-24T12:02:05Z');
    PERFORM pg_temp.history(the_payment, 4);
    RETURN the_payment;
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

-- The set-off is decided for payment n, as the store saves it: the row only, the payment still ready to settle.
CREATE FUNCTION pg_temp.decide(n INT, decided JSONB) RETURNS VOID LANGUAGE plpgsql AS $$
BEGIN
    UPDATE gateway.crypto_payment SET set_off = decided, row_version = row_version + 1 WHERE payment_id = pg_temp.payment_id(n);
END $$;

-- The rest is sent at the moment given, as the store saves it: the row, then the new event.
CREATE FUNCTION pg_temp.send(n INT, amount TEXT, moment TIMESTAMPTZ DEFAULT '2026-11-25T18:00:00Z') RETURNS VOID LANGUAGE plpgsql AS $$
BEGIN
    UPDATE gateway.crypto_payment
       SET status = 'SETTLEMENT_SENT',
           settlement_transfer = jsonb_build_object('amount', jsonb_build_object('asset', 'USDC@ethereum', 'amount', amount)),
           settlement_transaction_hash = '0x' || repeat('b', 62) || lpad(n::text, 2, '0'),
           updated_at = moment, row_version = row_version + 1
     WHERE payment_id = pg_temp.payment_id(n);
    INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.payment_id(n), 5, 'READY_TO_SETTLE', 'SETTLEMENT_SENT', moment, 'SETTLEMENT_BROADCAST');
END $$;

-- A settlement taken whole closes the payment at the moment given, with its set-off saved in the same step, as the store saves it.
CREATE FUNCTION pg_temp.close(n INT, decided JSONB, moment TIMESTAMPTZ DEFAULT '2026-11-25T18:00:00Z') RETURNS VOID LANGUAGE plpgsql AS $$
BEGIN
    UPDATE gateway.crypto_payment
       SET status = 'COMPLETED', set_off = decided, updated_at = moment, row_version = row_version + 1
     WHERE payment_id = pg_temp.payment_id(n);
    INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.payment_id(n), 5, 'READY_TO_SETTLE', 'COMPLETED', moment, 'SETTLED_BY_SET_OFF');
END $$;

-- A payment sent before this migration: sent with no set-off decided. The database's own guards (which are proved below) would refuse
-- that to any session that applies them, so this one steps outside them to make it, as the gateway's old code did.
CREATE FUNCTION pg_temp.legacy_sent(n INT) RETURNS VOID LANGUAGE plpgsql AS $$
BEGIN
    PERFORM pg_temp.payment(n);
    SET LOCAL session_replication_role = replica;
    PERFORM pg_temp.send(n, '114.4114');
    SET LOCAL session_replication_role = origin;
END $$;

-- Passes when the database's own words for a refusal include the words given.
CREATE FUNCTION pg_temp.refused_because(message TEXT, words TEXT) RETURNS VOID LANGUAGE plpgsql AS $$
BEGIN
    IF position(words IN message) = 0 THEN
        RAISE EXCEPTION 'FAILED: refused, but not for this reason: "%" does not say "%"', message, words;
    END IF;
END $$;

DO $$ BEGIN PERFORM pg_temp.payment(n) FROM generate_series(1, 30) AS n; END $$;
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
         WHERE table_schema = 'gateway' AND table_name = 'crypto_payment' AND column_name = 'set_off')
       IS DISTINCT FROM 'jsonb:YES' THEN
        RAISE EXCEPTION 'FAILED: a crypto payment''s set-off is not a nullable JSON document';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM gateway.crypto_payment_transition WHERE from_status = 'READY_TO_SETTLE' AND to_status = 'COMPLETED') THEN
        RAISE EXCEPTION 'FAILED: a payment taken whole for what its merchant owed cannot be completed without a send';
    END IF;
    RAISE NOTICE 'ok: a crypto payment has a nullable set-off, and may be completed without a send';

    -- The ordinary cases: nothing taken, part taken, all taken.
    PERFORM pg_temp.decide(1, pg_temp.set_off('0', '0'));
    PERFORM pg_temp.send(1, '114.4114');
    PERFORM pg_temp.decide(2, pg_temp.set_off('5000.00', '59'));
    PERFORM pg_temp.send(2, '55.4114');
    PERFORM pg_temp.close(3, pg_temp.set_off('9695.89', '114.4114'));
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    IF (SELECT array_agg(status ORDER BY payment_id) FROM gateway.crypto_payment
         WHERE payment_id IN (pg_temp.payment_id(1), pg_temp.payment_id(2), pg_temp.payment_id(3)))
       IS DISTINCT FROM ARRAY['SETTLEMENT_SENT', 'SETTLEMENT_SENT', 'COMPLETED'] THEN
        RAISE EXCEPTION 'FAILED: the payments did not reach the states their set-offs lead to';
    END IF;
    RAISE NOTICE 'ok: a settlement is sent whole, sent less what was taken, or closed without a send when all of it was taken';

    -- A set-off is not decided when a payment is made (OR011).
    BEGIN
        INSERT INTO gateway.crypto_payment (
            payment_id, client_id, customer_id, merchant_address, status,
            price_asset_key, price_amount, pay_asset_key, pay_amount, market_rate,
            settlement_kind, service_fee, gst_amount, network_fee, settlement_amount, pivot_amount, pivot_asset_key,
            price_path, pricing_policy_version, quote_created_at, pay_by, created_at, updated_at, set_off)
        SELECT pg_temp.payment_id(99), client_id, customer_id, merchant_address, 'AWAITING_DEPOSIT',
               price_asset_key, price_amount, pay_asset_key, pay_amount, market_rate,
               settlement_kind, service_fee, gst_amount, network_fee, settlement_amount, pivot_amount, pivot_asset_key,
               price_path, pricing_policy_version, quote_created_at, pay_by, created_at, updated_at, pg_temp.set_off('0', '0')
          FROM gateway.crypto_payment WHERE payment_id = pg_temp.payment_id(30);
        RAISE EXCEPTION 'FAILED: a payment was made with a set-off already decided';
    EXCEPTION WHEN SQLSTATE 'OR011' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'not when the payment is made');
    END;

    -- Nor before the payment is ready to settle, nor in the step that sends it, fails it or closes it as a different step, nor after
    -- it is sent (OR011).
    PERFORM pg_temp.payment(40, 3, 'RECEIVED', NULL); -- received, and not yet approved
    BEGIN
        PERFORM pg_temp.decide(40, pg_temp.set_off('0', '0'));
        RAISE EXCEPTION 'FAILED: a set-off was decided for a payment not yet ready to settle';
    EXCEPTION WHEN SQLSTATE 'OR011' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only while the payment is ready to settle');
    END;
    BEGIN
        UPDATE gateway.crypto_payment SET status = 'READY_TO_SETTLE', set_off = pg_temp.set_off('0', '0') WHERE payment_id = pg_temp.payment_id(40);
        RAISE EXCEPTION 'FAILED: a set-off was decided in the same step that approved the payment';
    EXCEPTION WHEN SQLSTATE 'OR011' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only while the payment is ready to settle');
    END;
    BEGIN
        UPDATE gateway.crypto_payment SET status = 'SETTLEMENT_SENT', set_off = pg_temp.set_off('0', '0') WHERE payment_id = pg_temp.payment_id(4);
        RAISE EXCEPTION 'FAILED: a set-off was decided in the same step that sent the payment';
    EXCEPTION WHEN SQLSTATE 'OR011' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only while the payment is ready to settle');
    END;
    BEGIN
        UPDATE gateway.crypto_payment SET status = 'FAILED', set_off = pg_temp.set_off('0', '0') WHERE payment_id = pg_temp.payment_id(4);
        RAISE EXCEPTION 'FAILED: a set-off was decided in the same step that failed the payment';
    EXCEPTION WHEN SQLSTATE 'OR011' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only while the payment is ready to settle');
    END;
    PERFORM pg_temp.decide(5, pg_temp.set_off('0', '0'));
    PERFORM pg_temp.send(5, '114.4114');
    BEGIN
        UPDATE gateway.crypto_payment SET set_off = NULL WHERE payment_id = pg_temp.payment_id(5);
        RAISE EXCEPTION 'FAILED: a set-off was taken off a sent payment';
    EXCEPTION WHEN SQLSTATE 'OR011' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'never changes');
    END;
    PERFORM pg_temp.legacy_sent(42);                            -- sent before this migration, with no set-off, and now going on to its end
    BEGIN
        PERFORM pg_temp.decide(42, pg_temp.set_off('7.00', '0.0826'));
        RAISE EXCEPTION 'FAILED: a set-off was decided after the payment was sent';
    EXCEPTION WHEN SQLSTATE 'OR011' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only while the payment is ready to settle');
    END;
    UPDATE gateway.crypto_payment SET settlement_confirmations = 12, updated_at = '2026-11-25T18:09:00Z', row_version = row_version + 1
     WHERE payment_id = pg_temp.payment_id(42);
    UPDATE gateway.crypto_payment SET status = 'COMPLETED', updated_at = '2026-11-25T18:10:00Z', row_version = row_version + 1
     WHERE payment_id = pg_temp.payment_id(42);
    INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.payment_id(42), 6, 'SETTLEMENT_SENT', 'COMPLETED', '2026-11-25T18:10:00Z', 'SETTLEMENT_CONFIRMED');
    RAISE NOTICE 'ok: a set-off is decided only while the payment is ready to settle';

    -- Once written it never changes (OR011).
    PERFORM pg_temp.decide(6, pg_temp.set_off('1000.00', '11.8'));
    BEGIN
        PERFORM pg_temp.decide(6, pg_temp.set_off('2000.00', '23.6'));
        RAISE EXCEPTION 'FAILED: a set-off was changed';
    EXCEPTION WHEN SQLSTATE 'OR011' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'never changes');
    END;
    BEGIN
        PERFORM pg_temp.decide(6, NULL);
        RAISE EXCEPTION 'FAILED: a set-off was taken off';
    EXCEPTION WHEN SQLSTATE 'OR011' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'never changes');
    END;
    BEGIN
        PERFORM pg_temp.decide(6, pg_temp.set_off('1000.00', '11.8')); -- written again as it is: no change
        RAISE NOTICE 'ok: a set-off written again as it is, is no change';
    EXCEPTION WHEN SQLSTATE 'OR011' THEN
        RAISE EXCEPTION 'FAILED: a set-off written again as it was was refused';
    END;
    RAISE NOTICE 'ok: what was taken out of a settlement never changes once written';

    -- In the payment's own assets (OR011).
    BEGIN
        PERFORM pg_temp.decide(7, pg_temp.set_off('100.00', '1.18', 'USD'));
        RAISE EXCEPTION 'FAILED: a set-off repaid a debt in a currency the payment was not priced in';
    EXCEPTION WHEN SQLSTATE 'OR011' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'in the currency the payment was priced in');
    END;
    BEGIN
        PERFORM pg_temp.decide(7, pg_temp.set_off('100.00', '0.0005', 'INR', 'ETH@ethereum'));
        RAISE EXCEPTION 'FAILED: a set-off took an asset the settlement is not in';
    EXCEPTION WHEN SQLSTATE 'OR011' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'settlement''s own asset');
    END;
    BEGIN
        PERFORM pg_temp.decide(7, jsonb_set(pg_temp.set_off('100.00', '1.18'), '{repaid}', '{"amount": "100.00"}'));
        RAISE EXCEPTION 'FAILED: a set-off repaid a debt in no currency at all';
    EXCEPTION WHEN SQLSTATE 'OR011' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'in the currency the payment was priced in');
    END;
    BEGIN
        PERFORM pg_temp.decide(7, jsonb_set(pg_temp.set_off('100.00', '1.18'), '{taken}', '{"amount": "1.18"}'));
        RAISE EXCEPTION 'FAILED: a set-off took crypto of no kind';
    EXCEPTION WHEN SQLSTATE 'OR011' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'settlement''s own asset');
    END;
    RAISE NOTICE 'ok: a set-off repays a debt in the currency the payment was priced in with the settlement''s own asset';

    -- Both amounts or neither, never negative, and never more than the merchant would be sent (OR011).
    BEGIN
        PERFORM pg_temp.decide(8, pg_temp.set_off('100.00', '0'));
        RAISE EXCEPTION 'FAILED: a debt was repaid with nothing taken';
    EXCEPTION WHEN SQLSTATE 'OR011' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'or does neither');
    END;
    BEGIN
        PERFORM pg_temp.decide(8, pg_temp.set_off('0', '1.18'));
        RAISE EXCEPTION 'FAILED: crypto was taken for no debt';
    EXCEPTION WHEN SQLSTATE 'OR011' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'or does neither');
    END;
    BEGIN
        PERFORM pg_temp.decide(8, pg_temp.set_off('-100.00', '-1.18'));
        RAISE EXCEPTION 'FAILED: a set-off gave the merchant money';
    EXCEPTION WHEN SQLSTATE 'OR011' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'or does neither');
    END;
    BEGIN
        PERFORM pg_temp.decide(8, pg_temp.set_off('-100.00', '0'));
        RAISE EXCEPTION 'FAILED: a set-off repaid less than nothing';
    EXCEPTION WHEN SQLSTATE 'OR011' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'or does neither');
    END;
    BEGIN
        PERFORM pg_temp.decide(8, pg_temp.set_off('0', '-1.18'));
        RAISE EXCEPTION 'FAILED: a set-off took less than nothing';
    EXCEPTION WHEN SQLSTATE 'OR011' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'or does neither');
    END;
    BEGIN
        PERFORM pg_temp.decide(8, pg_temp.set_off('9695.90', '114.411401'));
        RAISE EXCEPTION 'FAILED: a set-off took more than the merchant would be sent';
    EXCEPTION WHEN SQLSTATE 'OR011' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'would be sent only');
    END;
    RAISE NOTICE 'ok: a set-off takes and repays together, never a negative amount, and never more than the merchant would be sent';

    -- In the shape the store writes it (the column's own check).
    BEGIN
        PERFORM pg_temp.decide(9, jsonb_set(pg_temp.set_off('0', '0'), '{decidedAt}', '0'));
        RAISE EXCEPTION 'FAILED: a set-off with no time it was decided was kept';
    EXCEPTION WHEN check_violation THEN
        GET STACKED DIAGNOSTICS constraint_name = CONSTRAINT_NAME;
        IF constraint_name IS DISTINCT FROM 'ck_crypto_payment_set_off_shape' THEN
            RAISE EXCEPTION 'FAILED: refused, but by % and not by the check on the set-off''s shape', constraint_name;
        END IF;
    END;
    BEGIN
        PERFORM pg_temp.decide(9, pg_temp.set_off('0', '0') - 'rate');
        RAISE EXCEPTION 'FAILED: a set-off with no rate was kept';
    EXCEPTION WHEN check_violation THEN
        GET STACKED DIAGNOSTICS constraint_name = CONSTRAINT_NAME;
        IF constraint_name IS DISTINCT FROM 'ck_crypto_payment_set_off_shape' THEN
            RAISE EXCEPTION 'FAILED: refused, but by % and not by the check on the set-off''s shape', constraint_name;
        END IF;
    END;
    -- The check also stands for what was repaid and what was taken, which the guard above would refuse first: so it is proved
    -- here with the guard stepped outside of, as for a row the guard never saw.
    SET LOCAL session_replication_role = replica;
    BEGIN
        PERFORM pg_temp.decide(9, pg_temp.set_off('0', '0') - 'repaid');
        RAISE EXCEPTION 'FAILED: a set-off with no debt repaid was kept';
    EXCEPTION WHEN check_violation THEN
        GET STACKED DIAGNOSTICS constraint_name = CONSTRAINT_NAME;
        IF constraint_name IS DISTINCT FROM 'ck_crypto_payment_set_off_shape' THEN
            RAISE EXCEPTION 'FAILED: refused, but by % and not by the check on the set-off''s shape', constraint_name;
        END IF;
    END;
    BEGIN
        PERFORM pg_temp.decide(9, pg_temp.set_off('0', '0') - 'taken');
        RAISE EXCEPTION 'FAILED: a set-off with no crypto taken was kept';
    EXCEPTION WHEN check_violation THEN
        GET STACKED DIAGNOSTICS constraint_name = CONSTRAINT_NAME;
        IF constraint_name IS DISTINCT FROM 'ck_crypto_payment_set_off_shape' THEN
            RAISE EXCEPTION 'FAILED: refused, but by % and not by the check on the set-off''s shape', constraint_name;
        END IF;
    END;
    SET LOCAL session_replication_role = origin;
    RAISE NOTICE 'ok: a set-off is kept only in the shape the store writes';

    -- A payment is not sent before its set-off is decided (OR012), and then only what is left (OR012).
    BEGIN
        PERFORM pg_temp.send(10, '114.4114');
        RAISE EXCEPTION 'FAILED: a payment was sent before what its merchant owed was decided';
    EXCEPTION WHEN SQLSTATE 'OR012' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'decided before its settlement is sent');
    END;
    PERFORM pg_temp.decide(10, pg_temp.set_off('5000.00', '59'));
    BEGIN
        PERFORM pg_temp.send(10, '114.4114');
        RAISE EXCEPTION 'FAILED: a payment was sent whole after part of it was taken';
    EXCEPTION WHEN SQLSTATE 'OR012' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'what is left after the set-off');
    END;
    BEGIN
        PERFORM pg_temp.send(10, '55.411399');
        RAISE EXCEPTION 'FAILED: a payment was sent a little less than what was left';
    EXCEPTION WHEN SQLSTATE 'OR012' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'what is left after the set-off');
    END;
    BEGIN
        PERFORM pg_temp.send(10, '55.411401');
        RAISE EXCEPTION 'FAILED: a payment was sent a little more than what was left';
    EXCEPTION WHEN SQLSTATE 'OR012' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'what is left after the set-off');
    END;
    BEGIN
        UPDATE gateway.crypto_payment SET status = 'SETTLEMENT_SENT', updated_at = '2026-11-25T18:00:00Z', row_version = row_version + 1
         WHERE payment_id = pg_temp.payment_id(10); -- sent, but with no transfer recorded
        INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.payment_id(10), 5, 'READY_TO_SETTLE', 'SETTLEMENT_SENT', '2026-11-25T18:00:00Z', 'SETTLEMENT_BROADCAST');
        RAISE EXCEPTION 'FAILED: a payment was sent with no transfer to show for it';
    EXCEPTION WHEN SQLSTATE 'OR012' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'what is left after the set-off');
    END;
    SELECT status INTO current_status FROM gateway.crypto_payment WHERE payment_id = pg_temp.payment_id(10);
    IF current_status <> 'READY_TO_SETTLE' OR (SELECT count(*) FROM gateway.crypto_payment_event WHERE payment_id = pg_temp.payment_id(10)) <> 4 THEN
        RAISE EXCEPTION 'FAILED: a refused send left the payment or its history changed (%)', current_status;
    END IF;
    PERFORM pg_temp.send(10, '55.4114');
    RAISE NOTICE 'ok: a payment is sent only once its set-off is decided, and then only what is left';

    -- The time comes first: a payment sent before its merchant falls due is refused as that (OR008), set-off decided or not.
    PERFORM pg_temp.decide(11, pg_temp.set_off('0', '0'));
    BEGIN
        PERFORM pg_temp.send(11, '114.4114', '2026-11-25T17:59:59.999999Z');
        RAISE EXCEPTION 'FAILED: a payment was sent a microsecond before its merchant fell due';
    EXCEPTION WHEN SQLSTATE 'OR008' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'before its merchant falls due');
    END;
    BEGIN
        PERFORM pg_temp.send(16, '114.4114', '2026-11-25T17:59:59.999999Z'); -- with no set-off decided either, the time is what is refused first
        RAISE EXCEPTION 'FAILED: a payment with no set-off decided was sent a microsecond before its merchant fell due';
    EXCEPTION WHEN SQLSTATE 'OR008' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'before its merchant falls due');
    END;
    RAISE NOTICE 'ok: a payment is not sent before its merchant falls due, and that is refused as it was before set-offs';

    -- A payment is completed without a send only when all of it was taken (OR012), and not before it falls due (OR012).
    BEGIN
        PERFORM pg_temp.close(12, pg_temp.set_off('5000.00', '59'));
        RAISE EXCEPTION 'FAILED: a payment was completed without a send though only part of it was taken';
    EXCEPTION WHEN SQLSTATE 'OR012' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only when its whole settlement was taken');
    END;
    BEGIN
        PERFORM pg_temp.close(12, pg_temp.set_off('9695.88', '114.411399'));
        RAISE EXCEPTION 'FAILED: a payment was completed without a send though a little of it was left';
    EXCEPTION WHEN SQLSTATE 'OR012' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only when its whole settlement was taken');
    END;
    BEGIN
        PERFORM pg_temp.close(12, NULL);
        RAISE EXCEPTION 'FAILED: a payment was completed without a send or a set-off';
    EXCEPTION WHEN SQLSTATE 'OR012' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'decided before its settlement is sent or closed');
    END;
    BEGIN
        PERFORM pg_temp.close(12, pg_temp.set_off('9695.89', '114.4114'), '2026-11-25T17:59:59.999999Z');
        RAISE EXCEPTION 'FAILED: a payment was closed a microsecond before its merchant fell due';
    EXCEPTION WHEN SQLSTATE 'OR012' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'before its merchant falls due');
    END;
    BEGIN
        UPDATE gateway.crypto_payment
           SET settlement_transfer = jsonb_build_object('amount', jsonb_build_object('asset', 'USDC@ethereum', 'amount', '114.4114')),
               settlement_transaction_hash = '0x' || repeat('c', 64)
         WHERE payment_id = pg_temp.payment_id(12); -- a transfer that went out all the same
        PERFORM pg_temp.close(12, pg_temp.set_off('9695.89', '114.4114'));
        RAISE EXCEPTION 'FAILED: a payment with a transfer was completed as if nothing had been sent';
    EXCEPTION WHEN SQLSTATE 'OR012' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only when its whole settlement was taken');
    END;
    SELECT status INTO current_status FROM gateway.crypto_payment WHERE payment_id = pg_temp.payment_id(12);
    IF current_status <> 'READY_TO_SETTLE' OR (SELECT count(*) FROM gateway.crypto_payment_event WHERE payment_id = pg_temp.payment_id(12)) <> 4 THEN
        RAISE EXCEPTION 'FAILED: a refused close left the payment or its history changed (%)', current_status;
    END IF;
    PERFORM pg_temp.close(12, pg_temp.set_off('9695.89', '114.4114'));
    RAISE NOTICE 'ok: a payment is completed without a send only when all of it was taken, and not before it falls due';

    -- ... nor with no time fixed for the merchant to fall due, as a send is not (OR012).
    PERFORM pg_temp.payment(41, 4, 'READY_TO_SETTLE', NULL);
    BEGIN
        PERFORM pg_temp.close(41, pg_temp.set_off('9695.89', '114.4114'), '2036-01-01T00:00:00Z');
        RAISE EXCEPTION 'FAILED: a payment with no time fixed for its merchant to fall due was closed';
    EXCEPTION WHEN SQLSTATE 'OR012' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'no time is fixed');
    END;
    RAISE NOTICE 'ok: a payment with no time fixed is not closed, however late';

    -- Only the steps that send or close a settlement are held to this: giving up on a payment is not, and each payment stands alone.
    PERFORM pg_temp.decide(13, pg_temp.set_off('5000.00', '59'));
    INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.payment_id(13), 5, 'READY_TO_SETTLE', 'FAILED', '2026-11-25T18:00:00Z', 'SETTLEMENT_REFUSED');
    UPDATE gateway.crypto_payment SET status = 'FAILED', updated_at = '2026-11-25T18:00:00Z', row_version = row_version + 1
     WHERE payment_id = pg_temp.payment_id(13);
    PERFORM pg_temp.decide(14, pg_temp.set_off('0', '0'));
    PERFORM pg_temp.send(14, '114.4114');
    IF (SELECT set_off FROM gateway.crypto_payment WHERE payment_id = pg_temp.payment_id(15)) IS NOT NULL THEN
        RAISE EXCEPTION 'FAILED: a payment was given another payment''s set-off';
    END IF;
    RAISE NOTICE 'ok: giving up on a payment is not held back, and each payment keeps its own set-off';

    -- A closed payment goes no further.
    BEGIN
        INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.payment_id(12), 6, 'COMPLETED', 'SETTLEMENT_SENT', '2026-11-25T18:01:00Z', 'SETTLEMENT_BROADCAST');
        RAISE EXCEPTION 'FAILED: a closed payment was sent afterwards';
    EXCEPTION WHEN foreign_key_violation THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'fk_crypto_payment_event_transition'); -- refused as a move the state machine does not allow
    END;
    RAISE NOTICE 'ok: a payment closed by its set-off is never sent afterwards';

    -- Only a payment settled in the stablecoin has a set-off: one paid out in rupees is sold and paid out as before.
    PERFORM pg_temp.rupee_payment(50);
    BEGIN
        PERFORM pg_temp.decide(50, pg_temp.set_off('0', '0'));
        RAISE EXCEPTION 'FAILED: a payment paid out in rupees was given a set-off';
    EXCEPTION WHEN check_violation THEN
        GET STACKED DIAGNOSTICS constraint_name = CONSTRAINT_NAME;
        IF constraint_name IS DISTINCT FROM 'ck_crypto_payment_set_off_only_for_stablecoin' THEN
            RAISE EXCEPTION 'FAILED: refused, but by % and not by the check on payments paid out in rupees', constraint_name;
        END IF;
    END;
    RAISE NOTICE 'ok: a payment paid out in rupees has no set-off';

    -- Nothing is left to check at the end.
    SET CONSTRAINTS ALL IMMEDIATE;
END $$;

ROLLBACK;
