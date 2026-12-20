-- Constraint tests for 028_crypto_payment_settlement_due. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/028_crypto_payment_settlement_due_constraints.sql
--
-- Three guards, one error code each: OR006 (the time the merchant falls due to be paid is set once, while the payment is ready to
-- settle, and never changes), OR007 (the time agrees with the payment's history, checked when the transaction ends) and OR008 (the
-- stablecoin is sent only with a time fixed, and no earlier than it), and a check that only a payment settled in the stablecoin has
-- a time. Every refusal below is checked for its own code, and where a guard refuses for two reasons, for its own words too, so that
-- a case cannot pass because some other guard refused it.

BEGIN;

INSERT INTO gateway.asset (asset_key, kind, code, network, scale, network_fee_asset_key, name) VALUES
    ('INR', 'FIAT', 'INR', NULL, 2, NULL, 'Indian Rupee'),
    ('USD', 'FIAT', 'USD', NULL, 2, NULL, 'US Dollar'),
    ('ETH@ethereum', 'CRYPTO', 'ETH', 'ethereum', 18, 'ETH@ethereum', 'Ether'),
    ('USDC@ethereum', 'CRYPTO', 'USDC', 'ethereum', 6, 'ETH@ethereum', 'USD Coin on Ethereum')
ON CONFLICT (asset_key) DO NOTHING;
INSERT INTO gateway.api_client (client_id, display_name, key_sha256) VALUES
    ('client-028', 'Test client', repeat('8', 64));
INSERT INTO gateway.merchant_payouts (client_id) VALUES ('client-028');
INSERT INTO gateway.payout_destination (
    destination_id, client_id, kind, provider, reference, display, holder_name, name_match, risk, status, registered_at, usable_from)
VALUES ('d0280000-0000-0000-0000-000000000001', 'client-028', 'BANK_ACCOUNT', 'test-partner', 'bnf_028', 'Test Bank XXXX0028',
        'Test client', 'MATCHED', 'LOW', 'APPROVED', '2026-11-23T00:00:00Z', '2026-11-23T12:00:00Z');

CREATE FUNCTION pg_temp.payment_id(n INT) RETURNS UUID LANGUAGE sql AS $$
    SELECT ('a2800000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid;
$$;

-- Payment n of client-028, paid in 118 USDC and settled in the stablecoin (118 = 1.77 fee + 0.3186 GST + 1.5 network fee + 114.4114
-- to the merchant). By default it stands as the gateway leaves it once the screening has approved it: ready to settle, with the
-- history that says so (created 12:00:00, deposit seen 12:01:00, confirmed 12:02:00, approved 12:02:05), and with no time at which its
-- merchant falls due to be paid. With a shorter history ("through") it has the history of a payment that has not got that far.
CREATE FUNCTION pg_temp.payment(
    n INT, through INT DEFAULT 4, status TEXT DEFAULT 'READY_TO_SETTLE', due TIMESTAMPTZ DEFAULT NULL) RETURNS UUID LANGUAGE plpgsql AS $$
DECLARE
    the_payment UUID := pg_temp.payment_id(n);
    history TEXT[][] := ARRAY[
        ['AWAITING_DEPOSIT', '2026-11-24T12:00:00Z', 'PAYMENT_CREATED'],
        ['CONFIRMING',       '2026-11-24T12:01:00Z', 'DEPOSIT_SEEN'],
        ['RECEIVED',         '2026-11-24T12:02:00Z', 'DEPOSIT_CONFIRMED'],
        ['READY_TO_SETTLE',  '2026-11-24T12:02:05Z', 'COMPLIANCE_APPROVED']];
    step INT;
BEGIN
    INSERT INTO gateway.crypto_payment (
        payment_id, client_id, customer_id, merchant_address, status,
        price_asset_key, price_amount, pay_asset_key, pay_amount, market_rate,
        settlement_kind, service_fee, gst_amount, network_fee, settlement_amount, pivot_amount, pivot_asset_key,
        price_path, pricing_policy_version, quote_created_at, pay_by, created_at, updated_at, settlement_due_at)
    VALUES (
        the_payment, 'client-028', 'cust_verified', '0x1111111111111111111111111111111111111111', status,
        'INR', 10000, 'USDC@ethereum', 118, 0.0118,
        'STABLECOIN', 1.77, 0.3186, 1.5, 114.4114, 118, 'USD',
        '[]', 'test', '2026-11-24T12:00:00Z', '2026-11-24T12:30:00Z', '2026-11-24T12:00:00Z', '2026-11-24T12:02:05Z', due);

    FOR step IN 1 .. through LOOP
        INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (the_payment, step, CASE WHEN step = 1 THEN NULL ELSE history[step - 1][1] END, history[step][1], history[step][2]::timestamptz, history[step][3]);
    END LOOP;
    RETURN the_payment;
END $$;

-- The merchant falls due at the time given (none at all, as a payment approved before the migration has), as the store saves the
-- step: the payment is saved with it, and no step is recorded, for the status does not change.
CREATE FUNCTION pg_temp.schedule(n INT, due TIMESTAMPTZ, moment TIMESTAMPTZ DEFAULT '2026-11-24T12:03:00Z') RETURNS VOID LANGUAGE plpgsql AS $$
BEGIN
    UPDATE gateway.crypto_payment SET settlement_due_at = due, updated_at = moment, row_version = row_version + 1
     WHERE payment_id = pg_temp.payment_id(n);
END $$;

-- The merchant is sent its stablecoin at the moment given, as the store saves it once what the merchant owes has been decided (030:
-- nothing was owed here): the decision, then the row with the transfer of the whole settlement, then the new event.
CREATE FUNCTION pg_temp.send(n INT, moment TIMESTAMPTZ) RETURNS VOID LANGUAGE plpgsql AS $$
BEGIN
    UPDATE gateway.crypto_payment
       SET set_off = jsonb_build_object(
               'repaid', jsonb_build_object('asset', 'INR', 'amount', '0'),
               'taken', jsonb_build_object('asset', 'USDC@ethereum', 'amount', '0'),
               'rate', '0.0118', 'decidedAt', '2026-11-24T12:03:00Z'),
           row_version = row_version + 1
     WHERE payment_id = pg_temp.payment_id(n) AND set_off IS NULL;
    UPDATE gateway.crypto_payment
       SET status = 'SETTLEMENT_SENT',
           settlement_transfer = jsonb_build_object('transactionHash', 'sent-' || n, 'amount', jsonb_build_object('asset', 'USDC@ethereum', 'amount', '114.4114')),
           settlement_transaction_hash = '0x' || repeat('b', 62) || lpad(n::text, 2, '0'),
           updated_at = moment, row_version = row_version + 1
     WHERE payment_id = pg_temp.payment_id(n);
    INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.payment_id(n), 5, 'READY_TO_SETTLE', 'SETTLEMENT_SENT', moment, 'SETTLEMENT_BROADCAST');
END $$;

-- A payment sent before these migrations: approved and sent with no time fixed and no set-off decided. The database's own guards (which
-- are proved below, and by 030) would refuse that to any session that applies them, so this one steps outside them to make it, as the
-- gateway's old code did.
CREATE FUNCTION pg_temp.legacy_sent(n INT) RETURNS VOID LANGUAGE plpgsql AS $$
BEGIN
    PERFORM pg_temp.payment(n);
    SET LOCAL session_replication_role = replica;
    INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.payment_id(n), 5, 'READY_TO_SETTLE', 'SETTLEMENT_SENT', '2026-11-24T12:03:00Z', 'SETTLEMENT_BROADCAST');
    UPDATE gateway.crypto_payment
       SET status = 'SETTLEMENT_SENT',
           settlement_transfer = jsonb_build_object('transactionHash', 'sent-' || n),
           settlement_transaction_hash = '0x' || repeat('b', 62) || lpad(n::text, 2, '0'),
           updated_at = '2026-11-24T12:03:00Z', row_version = row_version + 1
     WHERE payment_id = pg_temp.payment_id(n);
    SET LOCAL session_replication_role = origin;
END $$;

-- A payment paid out in rupees (10,000 = 50 spread + 150 fee + 27 GST + 5 payout charge + 9,768 to the merchant), with a time or not.
CREATE FUNCTION pg_temp.rupee_payment(n INT, due TIMESTAMPTZ DEFAULT NULL) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.crypto_payment (
        payment_id, client_id, customer_id, merchant_address, status,
        price_asset_key, price_amount, pay_asset_key, pay_amount, market_rate,
        settlement_kind, service_fee, gst_amount, network_fee, settlement_amount, spread, payout_fee, payout_rail, payout_destination_id,
        pivot_amount, pivot_asset_key, price_path, pricing_policy_version, quote_created_at, pay_by, created_at, updated_at, settlement_due_at)
    VALUES (
        pg_temp.payment_id(n), 'client-028', 'cust_verified', '', 'AWAITING_DEPOSIT',
        'INR', 10000, 'USDC@ethereum', 118, 0.0118,
        'RUPEES', 150, 27, 0, 9768, 50, 5, 'IMPS', 'd0280000-0000-0000-0000-000000000001',
        118, 'USD', '[]', 'test', '2026-11-24T12:00:00Z', '2026-11-24T12:30:00Z', '2026-11-24T12:00:00Z', '2026-11-24T12:00:00Z', due)
$$;

-- Passes when the database's own words for a refusal include the words given.
CREATE FUNCTION pg_temp.refused_because(message TEXT, words TEXT) RETURNS VOID LANGUAGE plpgsql AS $$
BEGIN
    IF position(words IN message) = 0 THEN
        RAISE EXCEPTION 'FAILED: refused, but not for this reason: "%" does not say "%"', message, words;
    END IF;
END $$;

DO $$ BEGIN PERFORM pg_temp.payment(n) FROM generate_series(1, 30) AS n; END $$;

DO $$
DECLARE
    refusal TEXT;
    current_status TEXT;
    constraint_name TEXT;
    due TIMESTAMPTZ;
BEGIN
    -- What the database knows.
    IF (SELECT format('%s:%s', data_type, is_nullable) FROM information_schema.columns
         WHERE table_schema = 'gateway' AND table_name = 'crypto_payment' AND column_name = 'settlement_due_at')
       IS DISTINCT FROM 'timestamp with time zone:YES' THEN
        RAISE EXCEPTION 'FAILED: the time a crypto payment falls due to be paid is not a nullable time with its zone';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_indexes
                    WHERE schemaname = 'gateway' AND tablename = 'crypto_payment' AND indexname = 'ix_crypto_payment_waiting_settlement'
                      AND indexdef LIKE '%(client_id, settlement_due_at)%' AND indexdef LIKE '%READY_TO_SETTLE%'
                      AND indexdef LIKE '%settlement_due_at IS NOT NULL%') THEN
        RAISE EXCEPTION 'FAILED: a merchant''s crypto payments waiting for their settlement have no index of their own';
    END IF;
    RAISE NOTICE 'ok: a crypto payment has a nullable time it falls due to be paid, and the payments waiting for it are indexed';

    -- The row and the history that proves it may be written in either order within a transaction: the two have to agree when the
    -- transaction ends, not at each statement. Here a payment is saved with its time, and its history follows.
    PERFORM pg_temp.payment(31, 4, 'READY_TO_SETTLE', '2026-11-25T18:00:00Z');

    -- A payment is given a time, or is left with none until the gateway first looks at it.
    PERFORM pg_temp.schedule(1, '2026-11-25T18:00:00Z');
    PERFORM pg_temp.schedule(2, '2026-11-24T12:03:00Z'); -- due the moment it is looked at: paid at once
    PERFORM pg_temp.schedule(14, '2026-11-24T12:02:05Z'); -- due the very moment it was approved
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    IF (SELECT array_agg(settlement_due_at ORDER BY payment_id) FROM gateway.crypto_payment
         WHERE payment_id IN (pg_temp.payment_id(1), pg_temp.payment_id(2), pg_temp.payment_id(3), pg_temp.payment_id(14)))
       IS DISTINCT FROM ARRAY['2026-11-25T18:00:00Z', '2026-11-24T12:03:00Z', NULL, '2026-11-24T12:02:05Z']::timestamptz[] THEN
        RAISE EXCEPTION 'FAILED: the times the payments fall due were not kept as given';
    END IF;
    RAISE NOTICE 'ok: a payment is given a time to fall due later, at once, at the moment it was approved, or none yet';

    -- The merchant is sent its stablecoin when it falls due, or after.
    PERFORM pg_temp.send(1, '2026-11-25T18:00:00Z'); -- the moment it falls due
    PERFORM pg_temp.send(2, '2026-11-24T12:03:00Z'); -- looked at and sent in the same moment
    PERFORM pg_temp.send(14, '2026-11-24T12:02:05Z'); -- approved, due and sent in the same moment
    PERFORM pg_temp.schedule(4, '2026-11-25T18:00:00Z');
    PERFORM pg_temp.send(4, '2026-11-26T09:30:00Z'); -- late
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    RAISE NOTICE 'ok: the merchant is sent its stablecoin from the moment it falls due';

    -- The payments go on to their ends with their times as they were.
    UPDATE gateway.crypto_payment SET status = 'COMPLETED', settlement_confirmations = 12, updated_at = '2026-11-25T18:20:00Z', row_version = row_version + 1
     WHERE payment_id = pg_temp.payment_id(1);
    INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.payment_id(1), 6, 'SETTLEMENT_SENT', 'COMPLETED', '2026-11-25T18:20:00Z', 'SETTLEMENT_CONFIRMED');
    UPDATE gateway.crypto_payment SET settlement_confirmations = 3, updated_at = '2026-11-24T12:04:00Z', row_version = row_version + 1
     WHERE payment_id = pg_temp.payment_id(2);
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    RAISE NOTICE 'ok: a payment with a time is changed in every other way as before';

    -- The time never changes (OR006).
    BEGIN
        UPDATE gateway.crypto_payment SET settlement_due_at = '2026-11-26T18:00:00Z' WHERE payment_id = pg_temp.payment_id(1);
        RAISE EXCEPTION 'FAILED: the time a payment falls due was put back';
    EXCEPTION WHEN SQLSTATE 'OR006' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'never changes');
    END;
    BEGIN
        UPDATE gateway.crypto_payment SET settlement_due_at = '2026-11-24T12:03:00Z' WHERE payment_id = pg_temp.payment_id(1);
        RAISE EXCEPTION 'FAILED: the time a payment falls due was brought forward';
    EXCEPTION WHEN SQLSTATE 'OR006' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'never changes');
    END;
    BEGIN
        UPDATE gateway.crypto_payment SET settlement_due_at = '2026-11-25T18:00:01Z' WHERE payment_id = pg_temp.payment_id(1);
        RAISE EXCEPTION 'FAILED: the time a payment falls due was moved by a second';
    EXCEPTION WHEN SQLSTATE 'OR006' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'never changes');
    END;
    BEGIN
        UPDATE gateway.crypto_payment SET settlement_due_at = NULL WHERE payment_id = pg_temp.payment_id(1);
        RAISE EXCEPTION 'FAILED: the time a payment falls due was taken away';
    EXCEPTION WHEN SQLSTATE 'OR006' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'never changes');
    END;
    BEGIN
        UPDATE gateway.crypto_payment SET settlement_due_at = settlement_due_at, updated_at = '2026-11-25T19:00:00Z' WHERE payment_id = pg_temp.payment_id(1);
        RAISE NOTICE 'ok: a time that is written again as it is, is no change';
    EXCEPTION WHEN SQLSTATE 'OR006' THEN
        RAISE EXCEPTION 'FAILED: a time written again as it was was refused';
    END;
    RAISE NOTICE 'ok: the time a payment falls due to be paid never changes, and is never taken away';

    -- The time is set while the payment is ready to settle, and then only (OR006).
    PERFORM pg_temp.payment(40, 3, 'RECEIVED');                 -- received, and not yet approved
    BEGIN
        UPDATE gateway.crypto_payment SET settlement_due_at = '2026-11-25T18:00:00Z' WHERE payment_id = pg_temp.payment_id(40);
        RAISE EXCEPTION 'FAILED: a payment that was not approved was given a time to fall due';
    EXCEPTION WHEN SQLSTATE 'OR006' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only while it is ready to settle');
    END;
    BEGIN
        UPDATE gateway.crypto_payment SET status = 'READY_TO_SETTLE', settlement_due_at = '2026-11-25T18:00:00Z' WHERE payment_id = pg_temp.payment_id(40);
        RAISE EXCEPTION 'FAILED: a payment was given a time to fall due in the same step that approved it';
    EXCEPTION WHEN SQLSTATE 'OR006' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only while it is ready to settle');
    END;
    BEGIN
        UPDATE gateway.crypto_payment SET status = 'SETTLEMENT_SENT', settlement_due_at = '2026-11-25T18:00:00Z' WHERE payment_id = pg_temp.payment_id(7);
        RAISE EXCEPTION 'FAILED: a payment was given a time to fall due in the same step that sent it';
    EXCEPTION WHEN SQLSTATE 'OR006' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only while it is ready to settle');
    END;
    BEGIN
        UPDATE gateway.crypto_payment SET status = 'FAILED', settlement_due_at = '2026-11-25T18:00:00Z' WHERE payment_id = pg_temp.payment_id(5);
        RAISE EXCEPTION 'FAILED: a payment that failed instead of being sent was given a time to fall due';
    EXCEPTION WHEN SQLSTATE 'OR006' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only while it is ready to settle');
    END;
    PERFORM pg_temp.legacy_sent(41);                            -- sent before this migration, with no time, and now going on to its end
    UPDATE gateway.crypto_payment SET settlement_confirmations = 5, updated_at = '2026-11-24T12:05:00Z', row_version = row_version + 1
     WHERE payment_id = pg_temp.payment_id(41);
    UPDATE gateway.crypto_payment SET status = 'COMPLETED', settlement_confirmations = 12, updated_at = '2026-11-24T12:09:00Z', row_version = row_version + 1
     WHERE payment_id = pg_temp.payment_id(41);
    INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.payment_id(41), 6, 'SETTLEMENT_SENT', 'COMPLETED', '2026-11-24T12:09:00Z', 'SETTLEMENT_CONFIRMED');
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    BEGIN
        UPDATE gateway.crypto_payment SET settlement_due_at = '2026-11-25T18:00:00Z' WHERE payment_id = pg_temp.payment_id(41);
        RAISE EXCEPTION 'FAILED: a payment sent with no time was given one afterwards';
    EXCEPTION WHEN SQLSTATE 'OR006' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only while it is ready to settle');
    END;
    RAISE NOTICE 'ok: the time a payment falls due is set while it is ready to settle, and not before or after; one sent before this migration goes on as it was';

    -- The time and the history agree, when the transaction ends (OR007).
    PERFORM pg_temp.schedule(6, '2026-11-25T18:00:00Z');
    SET CONSTRAINTS ALL IMMEDIATE; -- approved as it should be: that is checked and found right, so only the next change is left to check
    SET CONSTRAINTS ALL DEFERRED;
    PERFORM pg_temp.payment(42, 3);                             -- has the status of an approved payment, but its history stops before the approval
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    BEGIN
        PERFORM pg_temp.schedule(42, '2026-11-25T18:00:00Z');
        SET CONSTRAINTS ALL IMMEDIATE;
        RAISE EXCEPTION 'FAILED: a payment with a time to fall due was kept although its history shows it was never approved';
    EXCEPTION WHEN SQLSTATE 'OR007' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'never ready to settle');
    END;
    SET CONSTRAINTS ALL DEFERRED;
    BEGIN
        PERFORM pg_temp.payment(43, 1, 'AWAITING_DEPOSIT', '2026-11-25T18:00:00Z');
        SET CONSTRAINTS ALL IMMEDIATE;
        RAISE EXCEPTION 'FAILED: a payment was created with a time to fall due, before it was approved';
    EXCEPTION WHEN SQLSTATE 'OR007' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'never ready to settle');
    END;
    SET CONSTRAINTS ALL DEFERRED;
    BEGIN
        PERFORM pg_temp.schedule(8, '2026-11-24T12:02:04Z'); -- approved at 12:02:05, due a second before
        SET CONSTRAINTS ALL IMMEDIATE;
        RAISE EXCEPTION 'FAILED: a payment fell due before it was approved';
    EXCEPTION WHEN SQLSTATE 'OR007' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'before it was approved');
    END;
    SET CONSTRAINTS ALL DEFERRED;
    BEGIN
        PERFORM pg_temp.schedule(8, '2026-11-24T12:02:04.999999Z'); -- a microsecond before is before
        SET CONSTRAINTS ALL IMMEDIATE;
        RAISE EXCEPTION 'FAILED: a payment fell due a microsecond before it was approved';
    EXCEPTION WHEN SQLSTATE 'OR007' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'before it was approved');
    END;
    SET CONSTRAINTS ALL DEFERRED;
    RAISE NOTICE 'ok: the time a payment falls due is kept only when its history shows the approval, and is not before it';

    -- The merchant is sent its stablecoin no earlier than it falls due (OR008). The step is refused at once, not at the end.
    PERFORM pg_temp.schedule(9, '2026-11-25T18:00:00Z');
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    BEGIN
        PERFORM pg_temp.send(9, '2026-11-25T17:59:59Z');
        RAISE EXCEPTION 'FAILED: the merchant was sent its stablecoin a second before it fell due';
    EXCEPTION WHEN SQLSTATE 'OR008' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'before its merchant falls due');
    END;
    BEGIN
        PERFORM pg_temp.send(9, '2026-11-25T17:59:59.999999Z');
        RAISE EXCEPTION 'FAILED: the merchant was sent its stablecoin a microsecond before it fell due';
    EXCEPTION WHEN SQLSTATE 'OR008' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'before its merchant falls due');
    END;
    BEGIN
        PERFORM pg_temp.send(9, '2026-11-24T12:03:01Z'); -- the day it was approved, a day before it falls due
        RAISE EXCEPTION 'FAILED: the merchant was sent its stablecoin the day it was approved, a day before it fell due';
    EXCEPTION WHEN SQLSTATE 'OR008' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'before its merchant falls due');
    END;
    SELECT status INTO current_status FROM gateway.crypto_payment WHERE payment_id = pg_temp.payment_id(9);
    IF current_status <> 'READY_TO_SETTLE' OR (SELECT count(*) FROM gateway.crypto_payment_event WHERE payment_id = pg_temp.payment_id(9)) <> 4 THEN
        RAISE EXCEPTION 'FAILED: a refused step left the payment or its history changed (%)', current_status;
    END IF;
    PERFORM pg_temp.send(9, '2026-11-25T18:00:00Z');
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    RAISE NOTICE 'ok: the merchant is never sent its stablecoin before it falls due, a refused step leaves the payment as it was, and the step is taken when it is due';

    -- A payment with no time fixed is not sent at all (OR008): the gateway fixes it, on its first look, before it sends anything.
    BEGIN
        PERFORM pg_temp.send(10, '2026-11-24T12:03:00Z');
        RAISE EXCEPTION 'FAILED: the merchant was sent its stablecoin with no time fixed for it to fall due';
    EXCEPTION WHEN SQLSTATE 'OR008' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'no time is fixed');
    END;
    BEGIN
        PERFORM pg_temp.send(10, '2036-01-01T00:00:00Z'); -- however late
        RAISE EXCEPTION 'FAILED: the merchant was sent its stablecoin, however late, with no time fixed for it to fall due';
    EXCEPTION WHEN SQLSTATE 'OR008' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'no time is fixed');
    END;
    SELECT status INTO current_status FROM gateway.crypto_payment WHERE payment_id = pg_temp.payment_id(10);
    IF current_status <> 'READY_TO_SETTLE' OR (SELECT count(*) FROM gateway.crypto_payment_event WHERE payment_id = pg_temp.payment_id(10)) <> 4 THEN
        RAISE EXCEPTION 'FAILED: a refused step left the payment or its history changed (%)', current_status;
    END IF;
    PERFORM pg_temp.schedule(10, '2026-11-24T12:03:00Z'); -- the gateway looks at it, and then it is sent
    PERFORM pg_temp.send(10, '2026-11-24T12:03:00Z');
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    RAISE NOTICE 'ok: a payment with no time is not sent, and is sent once the gateway has fixed one';

    -- Only the step that sends is held back: a payment waiting for its day can still be given up on, and a time is no other's.
    PERFORM pg_temp.schedule(11, '2030-01-01T00:00:00Z');
    INSERT INTO gateway.crypto_payment_event (payment_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (pg_temp.payment_id(11), 5, 'READY_TO_SETTLE', 'FAILED', '2026-11-24T12:04:00Z', 'SETTLEMENT_REFUSED');
    UPDATE gateway.crypto_payment SET status = 'FAILED', updated_at = '2026-11-24T12:04:00Z', row_version = row_version + 1
     WHERE payment_id = pg_temp.payment_id(11);
    PERFORM pg_temp.schedule(12, '2030-01-01T00:00:00Z');
    PERFORM pg_temp.schedule(13, '2026-11-24T12:03:00Z');
    PERFORM pg_temp.send(13, '2026-11-24T12:03:00Z'); -- another payment waits until 2030; this one falls due at once
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    SELECT settlement_due_at INTO due FROM gateway.crypto_payment WHERE payment_id = pg_temp.payment_id(12);
    IF due <> '2030-01-01T00:00:00Z' THEN
        RAISE EXCEPTION 'FAILED: another payment''s time changed';
    END IF;
    RAISE NOTICE 'ok: giving up on a payment is not held back, and each payment waits for its own time';

    -- Only a payment settled in the stablecoin has a time; one paid out in rupees is sold and paid at once.
    PERFORM pg_temp.rupee_payment(50);
    BEGIN
        PERFORM pg_temp.rupee_payment(51, '2026-11-25T18:00:00Z');
        RAISE EXCEPTION 'FAILED: a payment paid out in rupees was given a time to fall due';
    EXCEPTION WHEN check_violation THEN
        GET STACKED DIAGNOSTICS constraint_name = CONSTRAINT_NAME;
        IF constraint_name IS DISTINCT FROM 'ck_crypto_payment_due_only_for_stablecoin' THEN
            RAISE EXCEPTION 'FAILED: refused, but by % and not by the check on payments paid out in rupees', constraint_name;
        END IF;
    END;
    BEGIN
        UPDATE gateway.crypto_payment SET settlement_due_at = '2026-11-25T18:00:00Z' WHERE payment_id = pg_temp.payment_id(50);
        RAISE EXCEPTION 'FAILED: a payment paid out in rupees was given a time to fall due afterwards';
    EXCEPTION WHEN SQLSTATE 'OR006' THEN
        GET STACKED DIAGNOSTICS refusal = MESSAGE_TEXT;
        PERFORM pg_temp.refused_because(refusal, 'only while it is ready to settle');
    END;
    RAISE NOTICE 'ok: a payment paid out in rupees has no time to fall due';

    -- Nothing is left to check at the end.
    SET CONSTRAINTS ALL IMMEDIATE;
END $$;

ROLLBACK;
