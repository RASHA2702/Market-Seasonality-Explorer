-- Constraint tests for 026_card_dispute_outcomes. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/026_card_dispute_outcome_constraints.sql

BEGIN;

INSERT INTO gateway.asset (asset_key, kind, code, network, scale, network_fee_asset_key, name) VALUES
    ('INR', 'FIAT', 'INR', NULL, 2, NULL, 'Indian Rupee'),
    ('USD', 'FIAT', 'USD', NULL, 2, NULL, 'US Dollar'),
    ('ETH@ethereum', 'CRYPTO', 'ETH', 'ethereum', 18, 'ETH@ethereum', 'Ether'),
    ('USDC@ethereum', 'CRYPTO', 'USDC', 'ethereum', 6, 'ETH@ethereum', 'USD Coin on Ethereum')
ON CONFLICT (asset_key) DO NOTHING;
INSERT INTO gateway.api_client (client_id, display_name, key_sha256) VALUES
    ('client-026', 'Test client', repeat('8', 64));

CREATE FUNCTION pg_temp.order_id(n INT) RETURNS UUID LANGUAGE sql AS $$
    SELECT ('80000000-0000-0000-0026-' || lpad(n::text, 12, '0'))::uuid;
$$;

CREATE FUNCTION pg_temp.attempt_id(n INT) RETURNS UUID LANGUAGE sql AS $$
    SELECT ('a0000000-0000-0000-0026-' || lpad(n::text, 12, '0'))::uuid;
$$;

CREATE FUNCTION pg_temp.dispute_id(n INT) RETURNS UUID LANGUAGE sql AS $$
    SELECT ('d0000000-0000-0000-0026-' || lpad(n::text, 12, '0'))::uuid;
$$;

-- Order n of client-026, completed, with one card payment of 10,000 INR (attempt n) that the processor took and kept.
CREATE FUNCTION pg_temp.paid_order(n INT) RETURNS UUID LANGUAGE plpgsql AS $$
DECLARE
    quote_id UUID := ('70000000-0000-0000-0026-' || lpad(n::text, 12, '0'))::uuid;
    order_id UUID := pg_temp.order_id(n);
    attempt_id UUID := pg_temp.attempt_id(n);
BEGIN
    INSERT INTO gateway.quote (
        quote_id, client_id, source_asset_key, source_amount, service_fee, net_source_amount,
        destination_asset_key, gross_destination_amount, network_fee, destination_amount,
        market_rate, customer_rate, pivot_asset_key, pivot_amount, price_path, pricing_policy_version, created_at, expires_at)
    VALUES (quote_id, 'client-026', 'INR', 10000, 150, 9850, 'USDC@ethereum', 115.64885, 1.5, 114.14885, 0.0118, 0.011741, 'USD', 118,
            '[]', 'test', '2026-11-24T12:00:00Z', '2026-11-24T12:01:00Z');
    INSERT INTO gateway.payment_order (
        order_id, client_id, customer_id, quote_id, destination_address, status, payment_deadline, created_at, updated_at)
    VALUES (order_id, 'client-026', 'cust_verified', quote_id, '0x1111111111111111111111111111111111111111', 'COMPLETED',
            '2026-11-24T12:15:00Z', '2026-11-24T12:00:30Z', '2026-11-24T12:30:00Z');
    INSERT INTO gateway.payment_attempt (
        attempt_id, order_id, client_id, method, amount_asset_key, amount, status, instrument_label, instrument_brand, instrument_last4,
        rail_reference, created_at, updated_at, expires_at, captured_at, provider_payment_id, refund_id, refunded_at, row_version)
    VALUES (attempt_id, order_id, 'client-026', 'CARD', 'INR', 10000, 'CAPTURED', 'Visa ····1111', 'Visa', '1111',
            'card_' || n, '2026-11-24T12:01:00Z', '2026-11-24T12:01:02Z', '2026-11-24T12:11:00Z', '2026-11-24T12:01:02Z',
            'gp_pay_026_' || n, NULL, NULL, 3);
    INSERT INTO gateway.payment_attempt_event (attempt_id, sequence, from_status, to_status, occurred_at, reason) VALUES
        (attempt_id, 1, NULL, 'STARTED', '2026-11-24T12:01:00Z', 'ATTEMPT_STARTED'),
        (attempt_id, 2, 'STARTED', 'AUTHORIZED', '2026-11-24T12:01:01Z', 'AUTHORIZED'),
        (attempt_id, 3, 'AUTHORIZED', 'CAPTURED', '2026-11-24T12:01:02Z', 'CAPTURED');
    RETURN order_id;
END $$;

-- The network's dispute of order n's payment (4,000 INR, opened 27 November 10:00, by default to be answered by 4 December 10:00),
-- with its opening step.
CREATE FUNCTION pg_temp.dispute(n INT, respond_by TIMESTAMPTZ DEFAULT '2026-12-04T10:00:00Z') RETURNS UUID LANGUAGE plpgsql AS $$
DECLARE
    the_dispute UUID := pg_temp.dispute_id(n);
BEGIN
    INSERT INTO gateway.card_dispute (
        dispute_id, order_id, attempt_id, client_id, network_case_id, amount_asset_key, amount, reason, status, opened_at, respond_by,
        created_at, updated_at, row_version)
    VALUES (the_dispute, pg_temp.order_id(n), pg_temp.attempt_id(n), 'client-026', 'sbx_cbk_026_' || n, 'INR', 4000, 'NOT_RECEIVED',
            'OPEN', '2026-11-27T10:00:00Z', respond_by, '2026-11-27T10:00:01Z', '2026-11-27T10:00:01Z', 1);
    INSERT INTO gateway.card_dispute_event (dispute_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (the_dispute, 1, NULL, 'OPEN', '2026-11-27T10:00:01Z', 'DISPUTE_OPENED');
    RETURN the_dispute;
END $$;

-- The dispute takes its next step, as the store saves it: the step is recorded, and the dispute moves with it.
CREATE FUNCTION pg_temp.step(n INT, new_status TEXT, cause TEXT, moment TIMESTAMPTZ, decided TIMESTAMPTZ DEFAULT NULL) RETURNS VOID
LANGUAGE plpgsql AS $$
DECLARE
    the_dispute UUID := pg_temp.dispute_id(n);
    last_step RECORD;
BEGIN
    SELECT sequence AS last_sequence, to_status AS last_status INTO last_step
      FROM gateway.card_dispute_event WHERE dispute_id = the_dispute ORDER BY sequence DESC LIMIT 1;
    INSERT INTO gateway.card_dispute_event (dispute_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (the_dispute, last_step.last_sequence + 1, last_step.last_status, new_status, moment, cause);
    UPDATE gateway.card_dispute
       SET status = new_status, updated_at = moment, decided_at = decided, row_version = row_version + 1
     WHERE dispute_id = the_dispute;
END $$;

-- The merchant answers: the step, and the evidence dated as the step is.
CREATE FUNCTION pg_temp.answer(n INT, words TEXT DEFAULT 'The parcel was delivered on 26 November and signed for.',
                               moment TIMESTAMPTZ DEFAULT '2026-11-28T10:00:00Z') RETURNS VOID LANGUAGE plpgsql AS $$
BEGIN
    PERFORM pg_temp.step(n, 'UNDER_REVIEW', 'EVIDENCE_SUBMITTED', moment);
    INSERT INTO gateway.card_dispute_evidence (dispute_id, body, submitted_at) VALUES (pg_temp.dispute_id(n), words, moment);
END $$;

DO $$ BEGIN PERFORM pg_temp.paid_order(n) FROM generate_series(1, 40) AS n; END $$;

DO $$
DECLARE
    steps INT;
    change TEXT;
BEGIN
    -- What the database knows.
    IF (SELECT array_agg(status || ':' || is_terminal::text ORDER BY status) FROM gateway.card_dispute_status)
       <> ARRAY['LOST:true', 'OPEN:false', 'UNDER_REVIEW:false', 'WON:true'] THEN
        RAISE EXCEPTION 'FAILED: the dispute statuses are not open, under review, won and lost';
    END IF;
    SELECT count(*) INTO steps FROM gateway.card_dispute_transition;
    IF steps <> 6 THEN
        RAISE EXCEPTION 'FAILED: a dispute has % legal steps, not 6', steps;
    END IF;
    RAISE NOTICE 'ok: a dispute is open, under review, won or lost, and won and lost are the end';

    BEGIN
        INSERT INTO gateway.card_dispute_transition (from_status, to_status, reason) VALUES ('OPEN', 'LOST', 'in_lower_case');
        RAISE EXCEPTION 'FAILED: a step was allowed for a cause that is not an upper-case code';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a step''s cause is an upper-case code';
    END;

    -- The history is checked when the transaction ends, so an answer and its step may be recorded in either order. This comes
    -- first, while every check is still as the migration made it: switching the checks about by hand, as the rest does, would
    -- hide whether they start out deferred.
    PERFORM pg_temp.dispute(14);
    INSERT INTO gateway.card_dispute_evidence (dispute_id, body, submitted_at) VALUES (pg_temp.dispute_id(14), 'Delivered.', '2026-11-28T10:00:00Z');
    PERFORM pg_temp.step(14, 'UNDER_REVIEW', 'EVIDENCE_SUBMITTED', '2026-11-28T10:00:00Z');
    RAISE NOTICE 'ok: an answer and its step may be recorded in either order';

    -- The steps a dispute takes.
    PERFORM pg_temp.dispute(1);
    PERFORM pg_temp.answer(1);
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    RAISE NOTICE 'ok: the merchant answers an open dispute with its evidence';

    PERFORM pg_temp.step(1, 'WON', 'NETWORK_RULED_FOR_MERCHANT', '2026-12-02T09:00:00Z', '2026-12-02T08:59:00Z');
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    RAISE NOTICE 'ok: the network rules for a merchant that answered';

    PERFORM pg_temp.dispute(2);
    PERFORM pg_temp.answer(2);
    PERFORM pg_temp.step(2, 'LOST', 'NETWORK_RULED_AGAINST_MERCHANT', '2026-12-02T09:00:00Z', '2026-12-02T08:59:00Z');
    PERFORM pg_temp.dispute(3);
    PERFORM pg_temp.step(3, 'LOST', 'NETWORK_RULED_AGAINST_MERCHANT', '2026-12-10T09:00:00Z', '2026-12-10T08:59:00Z');
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    RAISE NOTICE 'ok: the network rules against the merchant, whether or not it answered, and whenever';

    PERFORM pg_temp.dispute(4);
    PERFORM pg_temp.step(4, 'LOST', 'DISPUTE_ACCEPTED', '2026-11-28T10:00:00Z');
    PERFORM pg_temp.dispute(5);
    PERFORM pg_temp.step(5, 'LOST', 'DEADLINE_PASSED', '2026-12-04T10:00:00Z'); -- at the deadline itself
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    RAISE NOTICE 'ok: a dispute is lost when the merchant accepts it, or when the deadline passes';

    BEGIN
        PERFORM pg_temp.dispute(6);
        PERFORM pg_temp.step(6, 'WON', 'NETWORK_RULED_FOR_MERCHANT', '2026-11-30T10:00:00Z', '2026-11-30T09:00:00Z');
        RAISE EXCEPTION 'FAILED: the network ruled for a merchant that never answered';
    EXCEPTION WHEN foreign_key_violation THEN
        RAISE NOTICE 'ok: the network rules for a merchant only on a dispute it answered';
    END;

    BEGIN
        PERFORM pg_temp.dispute(6);
        PERFORM pg_temp.answer(6);
        PERFORM pg_temp.step(6, 'LOST', 'DISPUTE_ACCEPTED', '2026-11-29T10:00:00Z');
        RAISE EXCEPTION 'FAILED: a dispute under review was accepted';
    EXCEPTION WHEN foreign_key_violation THEN
        NULL;
    END;
    BEGIN
        PERFORM pg_temp.dispute(6);
        PERFORM pg_temp.answer(6);
        PERFORM pg_temp.step(6, 'LOST', 'DEADLINE_PASSED', '2026-12-05T10:00:00Z');
        RAISE EXCEPTION 'FAILED: a dispute under review was lost for passing its deadline';
    EXCEPTION WHEN foreign_key_violation THEN
        RAISE NOTICE 'ok: only an open dispute is accepted or lost for passing its deadline';
    END;

    BEGIN
        PERFORM pg_temp.dispute(6);
        PERFORM pg_temp.step(6, 'UNDER_REVIEW', 'DISPUTE_ACCEPTED', '2026-11-28T10:00:00Z');
        RAISE EXCEPTION 'FAILED: a dispute went under review by being accepted';
    EXCEPTION WHEN foreign_key_violation THEN
        NULL;
    END;
    BEGIN
        PERFORM pg_temp.dispute(6);
        PERFORM pg_temp.step(6, 'LOST', 'EVIDENCE_SUBMITTED', '2026-11-28T10:00:00Z');
        RAISE EXCEPTION 'FAILED: a dispute was lost by being answered';
    EXCEPTION WHEN foreign_key_violation THEN
        RAISE NOTICE 'ok: a step is taken only for its own cause';
    END;

    BEGIN
        PERFORM pg_temp.step(1, 'LOST', 'NETWORK_RULED_AGAINST_MERCHANT', '2026-12-03T09:00:00Z', '2026-12-03T08:59:00Z'); -- already won
        RAISE EXCEPTION 'FAILED: a won dispute was lost';
    EXCEPTION WHEN foreign_key_violation THEN
        NULL;
    END;
    BEGIN
        PERFORM pg_temp.step(3, 'WON', 'NETWORK_RULED_FOR_MERCHANT', '2026-12-11T09:00:00Z', '2026-12-11T08:59:00Z'); -- already lost
        RAISE EXCEPTION 'FAILED: a lost dispute was won';
    EXCEPTION WHEN foreign_key_violation THEN
        RAISE NOTICE 'ok: a dispute that has ended takes no further step';
    END;

    BEGIN
        PERFORM pg_temp.dispute(6);
        INSERT INTO gateway.card_dispute_event (dispute_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.dispute_id(6), 2, 'OPEN', 'OPEN', '2026-11-28T10:00:00Z', 'DISPUTE_OPENED');
        RAISE EXCEPTION 'FAILED: a dispute opened twice';
    EXCEPTION WHEN foreign_key_violation THEN
        NULL;
    END;
    BEGIN
        INSERT INTO gateway.card_dispute (
            dispute_id, order_id, attempt_id, client_id, network_case_id, amount_asset_key, amount, reason, status, opened_at, respond_by,
            created_at, updated_at, row_version)
        VALUES (pg_temp.dispute_id(6), pg_temp.order_id(6), pg_temp.attempt_id(6), 'client-026', 'sbx_cbk_026_6', 'INR', 1, 'FRAUD', 'OPEN',
                now(), now() + interval '7 days', now(), now(), 1);
        INSERT INTO gateway.card_dispute_event (dispute_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.dispute_id(6), 1, NULL, 'UNDER_REVIEW', now(), 'DISPUTE_OPENED');
        RAISE EXCEPTION 'FAILED: a dispute opened under review';
    EXCEPTION WHEN check_violation THEN
        NULL;
    END;
    BEGIN
        INSERT INTO gateway.card_dispute (
            dispute_id, order_id, attempt_id, client_id, network_case_id, amount_asset_key, amount, reason, status, opened_at, respond_by,
            created_at, updated_at, row_version)
        VALUES (pg_temp.dispute_id(6), pg_temp.order_id(6), pg_temp.attempt_id(6), 'client-026', 'sbx_cbk_026_6', 'INR', 1, 'FRAUD', 'OPEN',
                now(), now() + interval '7 days', now(), now(), 1);
        INSERT INTO gateway.card_dispute_event (dispute_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.dispute_id(6), 1, NULL, 'OPEN', now(), 'EVIDENCE_SUBMITTED');
        RAISE EXCEPTION 'FAILED: a dispute opened for another cause';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a dispute opens, and only opens, with its opening';
    END;

    -- Time: the deadline.
    BEGIN
        PERFORM pg_temp.dispute(6);
        PERFORM pg_temp.step(6, 'UNDER_REVIEW', 'EVIDENCE_SUBMITTED', '2026-12-04T10:00:00Z');
        RAISE EXCEPTION 'FAILED: a dispute was answered at its deadline';
    EXCEPTION WHEN SQLSTATE 'DP004' THEN
        NULL;
    END;
    BEGIN
        PERFORM pg_temp.dispute(6);
        PERFORM pg_temp.step(6, 'UNDER_REVIEW', 'EVIDENCE_SUBMITTED', '2026-12-05T10:00:00Z');
        RAISE EXCEPTION 'FAILED: a dispute was answered after its deadline';
    EXCEPTION WHEN SQLSTATE 'DP004' THEN
        NULL;
    END;
    PERFORM pg_temp.dispute(6);
    PERFORM pg_temp.answer(6, moment => '2026-12-04T09:59:59.999999Z');
    RAISE NOTICE 'ok: a dispute is answered only before its deadline';

    BEGIN
        PERFORM pg_temp.dispute(7);
        PERFORM pg_temp.step(7, 'LOST', 'DISPUTE_ACCEPTED', '2026-12-04T10:00:00Z');
        RAISE EXCEPTION 'FAILED: a dispute was accepted at its deadline';
    EXCEPTION WHEN SQLSTATE 'DP004' THEN
        NULL;
    END;
    BEGIN
        PERFORM pg_temp.dispute(7);
        PERFORM pg_temp.step(7, 'LOST', 'DISPUTE_ACCEPTED', '2026-12-09T10:00:00Z');
        RAISE EXCEPTION 'FAILED: a dispute was accepted after its deadline';
    EXCEPTION WHEN SQLSTATE 'DP004' THEN
        NULL;
    END;
    PERFORM pg_temp.dispute(7);
    PERFORM pg_temp.step(7, 'LOST', 'DISPUTE_ACCEPTED', '2026-12-04T09:59:59.999999Z');
    RAISE NOTICE 'ok: a dispute is accepted only before its deadline';

    BEGIN
        PERFORM pg_temp.dispute(8);
        PERFORM pg_temp.step(8, 'LOST', 'DEADLINE_PASSED', '2026-12-04T09:59:59.999999Z');
        RAISE EXCEPTION 'FAILED: a dispute was lost for passing a deadline that had not passed';
    EXCEPTION WHEN SQLSTATE 'DP004' THEN
        RAISE NOTICE 'ok: a dispute is lost for passing its deadline only once it has passed';
    END;

    -- The merchant's answer.
    PERFORM pg_temp.dispute(8);
    PERFORM pg_temp.answer(8, repeat('a', 5000));
    RAISE NOTICE 'ok: an answer may be as long as 5,000 characters';

    PERFORM pg_temp.dispute(12);
    PERFORM pg_temp.answer(12, 'x');
    RAISE NOTICE 'ok: an answer may be as short as one character';

    FOREACH change IN ARRAY ARRAY['', repeat('a', 5001), ' leading space', 'trailing space '] LOOP
        BEGIN
            PERFORM pg_temp.dispute(9);
            PERFORM pg_temp.answer(9, change);
            RAISE EXCEPTION 'FAILED: an answer of % was kept', left(change, 30);
        EXCEPTION WHEN check_violation THEN
            NULL;
        END;
    END LOOP;
    RAISE NOTICE 'ok: an answer is between 1 and 5,000 characters, trimmed';

    FOREACH change IN ARRAY ARRAY[
        'Card 4111111111111111 was used.', 'Card 4111 1111 1111 1111 was used.', 'Card 4111-1111-1111-1111 was used.',
        'Card 41111111111111111111 was used.', '1234567890123'] LOOP
        BEGIN
            PERFORM pg_temp.dispute(9);
            PERFORM pg_temp.answer(9, change);
            RAISE EXCEPTION 'FAILED: an answer with a card number was kept (%)', change;
        EXCEPTION WHEN check_violation THEN
            NULL;
        END;
    END LOOP;
    PERFORM pg_temp.dispute(9);
    PERFORM pg_temp.answer(9, E'Order 1234567 of 12 items, shipped on 2026-11-26.\nTracking: 123456789012.');
    RAISE NOTICE 'ok: an answer never holds a card number';

    BEGIN
        PERFORM pg_temp.dispute(13);
        PERFORM pg_temp.step(13, 'UNDER_REVIEW', 'EVIDENCE_SUBMITTED', '2026-11-28T10:00:00Z');
        INSERT INTO gateway.card_dispute_evidence (dispute_id, body, submitted_at) VALUES (pg_temp.dispute_id(13), 'Delivered.', NULL);
        RAISE EXCEPTION 'FAILED: an answer without a time was kept';
    EXCEPTION WHEN not_null_violation THEN
        RAISE NOTICE 'ok: an answer is dated';
    END;

    BEGIN
        INSERT INTO gateway.card_dispute_evidence (dispute_id, body, submitted_at) VALUES (pg_temp.dispute_id(1), 'Again.', now());
        RAISE EXCEPTION 'FAILED: a dispute was answered twice';
    EXCEPTION WHEN unique_violation THEN
        RAISE NOTICE 'ok: a dispute is answered once';
    END;
    BEGIN
        INSERT INTO gateway.card_dispute_evidence (dispute_id, body, submitted_at) VALUES (gen_random_uuid(), 'For no dispute.', now());
        RAISE EXCEPTION 'FAILED: an answer was kept for a dispute that does not exist';
    EXCEPTION WHEN foreign_key_violation THEN
        RAISE NOTICE 'ok: an answer is to a dispute';
    END;

    -- Nothing is left to check before a truncate is tried.
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    BEGIN
        UPDATE gateway.card_dispute_evidence SET body = 'Changed.' WHERE dispute_id = pg_temp.dispute_id(1);
        RAISE EXCEPTION 'FAILED: an answer was changed';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        NULL;
    END;
    BEGIN
        DELETE FROM gateway.card_dispute_evidence WHERE dispute_id = pg_temp.dispute_id(1);
        RAISE EXCEPTION 'FAILED: an answer was deleted';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        NULL;
    END;
    BEGIN
        TRUNCATE gateway.card_dispute_evidence;
        RAISE EXCEPTION 'FAILED: answers were truncated';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        RAISE NOTICE 'ok: an answer is never changed or deleted';
    END;

    -- The answer and the history agree.
    BEGIN
        PERFORM pg_temp.dispute(10);
        SET CONSTRAINTS ALL IMMEDIATE; -- the new dispute is checked and found right, so only the answer is left to check
        SET CONSTRAINTS ALL DEFERRED;
        INSERT INTO gateway.card_dispute_evidence (dispute_id, body, submitted_at) VALUES (pg_temp.dispute_id(10), 'Delivered.', now());
        SET CONSTRAINTS ALL IMMEDIATE;
        RAISE EXCEPTION 'FAILED: an answer was kept for a dispute whose history says nobody answered';
    EXCEPTION WHEN SQLSTATE 'DP001' THEN
        NULL;
    END;
    SET CONSTRAINTS ALL DEFERRED;
    BEGIN
        PERFORM pg_temp.dispute(10);
        PERFORM pg_temp.step(10, 'UNDER_REVIEW', 'EVIDENCE_SUBMITTED', '2026-11-28T10:00:00Z');
        SET CONSTRAINTS ALL IMMEDIATE;
        RAISE EXCEPTION 'FAILED: a dispute went under review without an answer';
    EXCEPTION WHEN SQLSTATE 'DP001' THEN
        NULL;
    END;
    SET CONSTRAINTS ALL DEFERRED;
    BEGIN
        PERFORM pg_temp.dispute(10);
        PERFORM pg_temp.step(10, 'UNDER_REVIEW', 'EVIDENCE_SUBMITTED', '2026-11-28T10:00:00Z');
        INSERT INTO gateway.card_dispute_evidence (dispute_id, body, submitted_at)
        VALUES (pg_temp.dispute_id(10), 'Delivered.', '2026-11-28T10:00:01Z');
        SET CONSTRAINTS ALL IMMEDIATE;
        RAISE EXCEPTION 'FAILED: an answer was dated differently from the step that says it was given';
    EXCEPTION WHEN SQLSTATE 'DP001' THEN
        RAISE NOTICE 'ok: an answer is kept exactly when the history says the merchant answered, and dated as that step is';
    END;
    SET CONSTRAINTS ALL DEFERRED;

    -- The network's ruling is dated.
    BEGIN
        PERFORM pg_temp.dispute(10);
        PERFORM pg_temp.step(10, 'LOST', 'DISPUTE_ACCEPTED', '2026-11-28T10:00:00Z', '2026-11-28T09:00:00Z');
        SET CONSTRAINTS ALL IMMEDIATE;
        RAISE EXCEPTION 'FAILED: a dispute the merchant accepted was given a ruling time';
    EXCEPTION WHEN SQLSTATE 'DP001' THEN
        NULL;
    END;
    SET CONSTRAINTS ALL DEFERRED;
    BEGIN
        PERFORM pg_temp.dispute(10);
        PERFORM pg_temp.step(10, 'LOST', 'DEADLINE_PASSED', '2026-12-04T10:00:00Z', '2026-12-04T10:00:00Z');
        SET CONSTRAINTS ALL IMMEDIATE;
        RAISE EXCEPTION 'FAILED: a dispute lost for passing its deadline was given a ruling time';
    EXCEPTION WHEN SQLSTATE 'DP001' THEN
        NULL;
    END;
    SET CONSTRAINTS ALL DEFERRED;
    BEGIN
        PERFORM pg_temp.dispute(10);
        PERFORM pg_temp.step(10, 'LOST', 'NETWORK_RULED_AGAINST_MERCHANT', '2026-12-02T09:00:00Z');
        SET CONSTRAINTS ALL IMMEDIATE;
        RAISE EXCEPTION 'FAILED: a ruling went undated';
    EXCEPTION WHEN SQLSTATE 'DP001' THEN
        RAISE NOTICE 'ok: the network''s ruling is dated exactly when the history says it ruled';
    END;
    SET CONSTRAINTS ALL DEFERRED;

    BEGIN
        PERFORM pg_temp.dispute(10);
        PERFORM pg_temp.step(10, 'LOST', 'NETWORK_RULED_AGAINST_MERCHANT', '2026-12-02T09:00:00Z', '2026-11-27T09:59:59.999999Z');
        RAISE EXCEPTION 'FAILED: the network ruled before the dispute opened';
    EXCEPTION WHEN check_violation THEN
        NULL;
    END;
    PERFORM pg_temp.dispute(10);
    PERFORM pg_temp.step(10, 'LOST', 'NETWORK_RULED_AGAINST_MERCHANT', '2026-12-02T09:00:00Z', '2026-11-27T10:00:00Z'); -- as it opened
    RAISE NOTICE 'ok: the network rules no earlier than the dispute opened';

    BEGIN
        PERFORM pg_temp.dispute(11);
        UPDATE gateway.card_dispute SET decided_at = '2026-12-02T09:00:00Z', row_version = 2 WHERE dispute_id = pg_temp.dispute_id(11);
        RAISE EXCEPTION 'FAILED: a dispute still going was given a ruling time';
    EXCEPTION WHEN check_violation THEN
        NULL;
    END;
    BEGIN
        PERFORM pg_temp.dispute(11);
        PERFORM pg_temp.answer(11);
        UPDATE gateway.card_dispute SET decided_at = '2026-12-02T09:00:00Z', row_version = row_version + 1 WHERE dispute_id = pg_temp.dispute_id(11);
        RAISE EXCEPTION 'FAILED: a dispute under review was given a ruling time';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: only a dispute that has ended has a ruling time';
    END;

    -- The status and the history agree.
    BEGIN
        PERFORM pg_temp.dispute(11);
        SET CONSTRAINTS ALL IMMEDIATE; -- the new dispute is checked and found right, so only its change is left to check
        SET CONSTRAINTS ALL DEFERRED;
        UPDATE gateway.card_dispute SET status = 'UNDER_REVIEW', updated_at = now(), row_version = 2 WHERE dispute_id = pg_temp.dispute_id(11);
        SET CONSTRAINTS ALL IMMEDIATE;
        RAISE EXCEPTION 'FAILED: a dispute moved without a step to say so';
    EXCEPTION WHEN SQLSTATE 'DP001' THEN
        NULL;
    END;
    SET CONSTRAINTS ALL DEFERRED;
    BEGIN
        PERFORM pg_temp.dispute(11);
        PERFORM pg_temp.answer(11);
        SET CONSTRAINTS ALL IMMEDIATE; -- the answered dispute is checked and found right, so only the change back is left to check
        SET CONSTRAINTS ALL DEFERRED;
        -- The dispute's own record is put back as it was, with the step and the answer still kept.
        UPDATE gateway.card_dispute SET status = 'OPEN', row_version = row_version + 1 WHERE dispute_id = pg_temp.dispute_id(11);
        SET CONSTRAINTS ALL IMMEDIATE;
        RAISE EXCEPTION 'FAILED: a dispute went back to a status its history has left';
    EXCEPTION WHEN SQLSTATE 'DP001' THEN
        NULL;
    END;
    SET CONSTRAINTS ALL DEFERRED;
    BEGIN
        PERFORM pg_temp.dispute(11);
        INSERT INTO gateway.card_dispute_event (dispute_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (pg_temp.dispute_id(11), 2, 'OPEN', 'LOST', '2026-11-28T10:00:00Z', 'DISPUTE_ACCEPTED');
        SET CONSTRAINTS ALL IMMEDIATE;
        RAISE EXCEPTION 'FAILED: a step was recorded without the dispute moving with it';
    EXCEPTION WHEN SQLSTATE 'DP001' THEN
        RAISE NOTICE 'ok: a dispute''s status is always where its history ends';
    END;
    SET CONSTRAINTS ALL DEFERRED;

    -- A dispute that has ended never changes.
    FOREACH change IN ARRAY ARRAY[
        'updated_at = now()',
        'status = ''LOST''',
        'status = ''OPEN''',
        'decided_at = decided_at + interval ''1 second''',
        'decided_at = NULL'] LOOP
        BEGIN
            EXECUTE format('UPDATE gateway.card_dispute SET %s, row_version = row_version + 1 WHERE dispute_id = %L', change, pg_temp.dispute_id(1));
            RAISE EXCEPTION 'FAILED: a won dispute was changed (%)', change;
        EXCEPTION WHEN SQLSTATE 'DP002' THEN
            NULL;
        END;
    END LOOP;
    BEGIN
        UPDATE gateway.card_dispute SET updated_at = now(), row_version = row_version + 1 WHERE dispute_id = pg_temp.dispute_id(4);
        RAISE EXCEPTION 'FAILED: a lost dispute was changed';
    EXCEPTION WHEN SQLSTATE 'DP002' THEN
        RAISE NOTICE 'ok: a dispute that has ended never changes';
    END;

    -- Every dispute kept has the history it ends with, and its answer and ruling agree with it.
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    RAISE NOTICE 'ok: every dispute kept agrees with its history';
END $$;

ROLLBACK;
