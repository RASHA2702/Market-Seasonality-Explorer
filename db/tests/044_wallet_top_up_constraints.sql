-- Constraint tests for 044_wallet_top_ups. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/044_wallet_top_up_constraints.sql

BEGIN;

INSERT INTO gateway.asset (asset_key, kind, code, network, scale, network_fee_asset_key, name) VALUES
    ('INR', 'FIAT', 'INR', NULL, 2, NULL, 'Indian Rupee'),
    ('USD', 'FIAT', 'USD', NULL, 2, NULL, 'US Dollar'),
    ('GBP', 'FIAT', 'GBP', NULL, 2, NULL, 'Pound Sterling'),
    ('JPY', 'FIAT', 'JPY', NULL, 0, NULL, 'Yen')
ON CONFLICT (asset_key) DO NOTHING;

-- Runs a statement that must be refused, and by the rule meant: expected is part of the error (the code of a trigger's rule and its
-- words, or the name of a constraint). A refused statement changes nothing.
CREATE FUNCTION pg_temp.must_refuse(what TEXT, statement TEXT, expected TEXT) RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    refusal TEXT;
BEGIN
    BEGIN
        EXECUTE statement;
    EXCEPTION WHEN OTHERS THEN
        refusal := SQLSTATE || ' ' || SQLERRM;
    END;
    IF refusal IS NULL THEN
        RAISE EXCEPTION 'FAILED: % (accepted: %)', what, statement;
    END IF;
    IF position(expected IN refusal) = 0 THEN
        RAISE EXCEPTION 'FAILED: % (refused by another rule: %)', what, refusal;
    END IF;
END $$;

-- What a commit checks, now; what comes next is left for the next commit again.
CREATE FUNCTION pg_temp.commit_now() RETURNS VOID LANGUAGE plpgsql AS $$
BEGIN
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
END $$;

-- The same, for something that must be refused at the commit and not before.
CREATE FUNCTION pg_temp.commit_must_refuse(what TEXT, statement TEXT, expected TEXT) RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    refusal TEXT;
    at_once BOOLEAN := TRUE;
BEGIN
    BEGIN
        EXECUTE statement;
        at_once := FALSE;
        SET CONSTRAINTS ALL IMMEDIATE;
    EXCEPTION WHEN OTHERS THEN
        refusal := SQLSTATE || ' ' || SQLERRM;
    END;
    SET CONSTRAINTS ALL DEFERRED;
    IF refusal IS NULL THEN
        RAISE EXCEPTION 'FAILED: % (accepted: %)', what, statement;
    END IF;
    IF at_once THEN
        RAISE EXCEPTION 'FAILED: % (refused before the commit: %)', what, refusal;
    END IF;
    IF position(expected IN refusal) = 0 THEN
        RAISE EXCEPTION 'FAILED: % (refused by another rule: %)', what, refusal;
    END IF;
END $$;

-- The ID of wallet n, of top-up t, and of the movement of top-up t.
CREATE FUNCTION pg_temp.id(n INTEGER) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$ SELECT ('e0440000-0000-0000-0000-' || lpad(n::TEXT, 12, '0'))::UUID $$;
CREATE FUNCTION pg_temp.top_up_id(t INTEGER) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$ SELECT ('e0440000-0000-0000-0001-' || lpad(t::TEXT, 12, '0'))::UUID $$;
CREATE FUNCTION pg_temp.movement_id(t INTEGER) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$ SELECT ('e0440000-0000-0000-0002-' || lpad(t::TEXT, 12, '0'))::UUID $$;

-- The wallet of somebody whose passport and visa were approved, with an empty balance in rupees.
CREATE FUNCTION pg_temp.open_wallet(n INTEGER) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.wallet (wallet_id, opened_at) VALUES (pg_temp.id(n), '2026-12-30T10:00:00Z');
    INSERT INTO wallet.holder (wallet_id, address, password_hash, signed_up_at)
    VALUES (pg_temp.id(n), 'visitor-' || n || '@example.com', 'pbkdf2-sha256:600000:' || repeat('s', 22) || ':' || repeat('h', 43), '2026-12-30T10:00:00Z');
    INSERT INTO wallet.person_check (
        check_id, wallet_id, status, passport, visa, provider, reference, person_reference, person_name, nationality, visa_until, findings, sent_at, since)
    VALUES (pg_temp.id(n), pg_temp.id(n), 'UNDER_REVIEW', 'XXXX0001', 'XXXX0030', 'a-company', 'check-' || n, 'person-' || n, 'Maya Testperson', 'UTO',
            '2027-01-29', '{}', '2026-12-30T10:00:00Z', '2026-12-30T10:00:00Z');
    UPDATE wallet.person_check SET status = 'APPROVED' WHERE check_id = pg_temp.id(n);
    INSERT INTO wallet.holder_action (wallet_id, sequence, action, reviewer, reason, check_id, occurred_at)
    VALUES (pg_temp.id(n), 1, 'PAPERS_APPROVED', 'asha', 'Saw both papers', pg_temp.id(n), '2026-12-30T10:00:00Z');
    INSERT INTO wallet.balance (wallet_id, asset_key, issuer, amount, movement_count, row_version)
    VALUES (pg_temp.id(n), 'INR', 'sandbox-wallet-issuer', 0, 0, 1);
$$;

-- Top-up t of wallet n: 5,000 rupees, 100 for us and 18 of GST, for 61.01 dollars. The columns named in p_other get another value.
CREATE FUNCTION pg_temp.offer(n INTEGER, t INTEGER, p_other JSONB DEFAULT '{}') RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.top_up
    SELECT (jsonb_populate_record(NULL::wallet.top_up, jsonb_build_object(
        'top_up_id', pg_temp.top_up_id(t), 'wallet_id', pg_temp.id(n), 'asset_key', 'INR', 'amount', 5000, 'fee', 100, 'tax', 18,
        'market_rate', 84.74576271, 'rate', 83.8983, 'card_asset_key', 'USD', 'charged', 61.01, 'offered_at', '2026-12-30T10:00:00Z',
        'held_until', '2026-12-30T10:10:00Z', 'status', 'OFFERED', 'since', '2026-12-30T10:00:00Z', 'row_version', 1) || p_other)).*;
$$;

-- The next step of top-up t: these columns get these values, and the version goes up by one.
CREATE FUNCTION pg_temp.step(t INTEGER, p_status TEXT, p_changes JSONB DEFAULT '{}') RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    kept wallet.top_up;
    made wallet.top_up;
BEGIN
    SELECT * INTO STRICT kept FROM wallet.top_up WHERE top_up_id = pg_temp.top_up_id(t);
    made := jsonb_populate_record(kept, jsonb_build_object('status', p_status, 'row_version', kept.row_version + 1) || p_changes);
    UPDATE wallet.top_up SET (
        top_up_id, wallet_id, asset_key, amount, fee, tax, market_rate, rate, card_asset_key, charged, offered_at, held_until, status, since,
        card_label, card_brand, card_last4, card_country, started_at, answer_by, rail_reference, tries_left, taken_at, movement_id, reason, row_version)
        = ROW (made.*)
     WHERE top_up_id = pg_temp.top_up_id(t);
END $$;

-- An entry in the books that belongs to p_subject. Its lines are written as {"ACCOUNT CURRENCY": amount}, more than nothing for a debit.
CREATE FUNCTION pg_temp.book(p_subject UUID, p_lines JSONB) RETURNS VOID LANGUAGE sql AS $$
    WITH entry AS (
        INSERT INTO ledger.journal_entry (entry_id, kind, order_id, posted_at)
        VALUES (gen_random_uuid(), 'WALLET_TEST', p_subject, '2026-12-30T10:00:00Z')
        RETURNING entry_id
    )
    INSERT INTO ledger.journal_line (entry_id, line_number, account_code, asset_key, side, amount)
    SELECT entry_id, row_number() OVER (), split_part(line.key, ' ', 1), split_part(line.key, ' ', 2),
           CASE WHEN line.value::NUMERIC > 0 THEN 'DEBIT' ELSE 'CREDIT' END, abs(line.value::NUMERIC)
      FROM entry, jsonb_each_text(p_lines) AS line
     WHERE line.value::NUMERIC <> 0;
$$;

-- What the gateway does at each step, as it does it. A card is given for top-up t, and approved at once.
CREATE FUNCTION pg_temp.start(t INTEGER, p_other JSONB DEFAULT '{}') RETURNS VOID LANGUAGE sql AS $$
    SELECT pg_temp.step(t, 'STARTED', '{"card_label": "Visa ····0000", "card_brand": "Visa", "card_last4": "0000", "card_country": "GB",
        "started_at": "2026-12-30T10:05:00Z", "answer_by": "2026-12-30T10:15:00Z", "since": "2026-12-30T10:05:00Z"}'::JSONB || p_other);
$$;
CREATE FUNCTION pg_temp.approve(t INTEGER) RETURNS VOID LANGUAGE sql AS $$
    SELECT pg_temp.start(t);
    SELECT pg_temp.step(t, 'APPROVED', jsonb_build_object('rail_reference', 'card_' || t));
$$;

-- The network took the money: 61.01 dollars that the licensed company holds and owes to the person.
CREATE FUNCTION pg_temp.take(t INTEGER, p_lines JSONB DEFAULT '{"assets:wallet_funds:sandbox-wallet-issuer USD": 61.01, "liabilities:wallet_card_money USD": -61.01}')
    RETURNS VOID LANGUAGE sql AS $$
    SELECT pg_temp.step(t, 'TAKEN', '{"taken_at": "2026-12-30T10:05:01Z"}');
    SELECT pg_temp.book(pg_temp.top_up_id(t), p_lines);
$$;

-- It goes into wallet n, as movement m. The lines named in p_other get another amount.
CREATE FUNCTION pg_temp.put_in(n INTEGER, t INTEGER, m INTEGER, p_other JSONB DEFAULT '{}', p_kind TEXT DEFAULT 'MONEY_ADDED', p_change NUMERIC DEFAULT 5000)
    RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.movement (movement_id, wallet_id, asset_key, number, kind, change, balance_after, description, request_id, occurred_at)
    SELECT pg_temp.movement_id(t), wallet_id, asset_key, m, p_kind, p_change, amount + p_change, 'Visa ····0000', 'request-' || t, '2026-12-30T10:05:02Z'
      FROM wallet.balance WHERE wallet_id = pg_temp.id(n);
    UPDATE wallet.balance SET amount = amount + p_change, movement_count = m, row_version = row_version + 1 WHERE wallet_id = pg_temp.id(n);
    SELECT pg_temp.step(t, 'ADDED', jsonb_build_object('movement_id', pg_temp.movement_id(t)));
    SELECT pg_temp.book(pg_temp.movement_id(t), jsonb_build_object(
        'assets:wallet_funds:sandbox-wallet-issuer INR', p_change, 'liabilities:wallet_balances INR', -p_change,
        'liabilities:wallet_card_money USD', 61.01, 'assets:wallet_funds:sandbox-wallet-issuer USD', -61.01,
        'assets:receivable_from_wallet_issuer:sandbox-wallet-issuer INR', 118, 'revenue:wallet_fees INR', -100,
        'liabilities:wallet_gst_payable INR', -18) || p_other);
$$;

-- Offers ----------------------------------------------------------------------------------------

DO $$
DECLARE
    -- What is wrong with an offer, and the rule that says so.
    wrong RECORD;
BEGIN
    PERFORM pg_temp.open_wallet(n) FROM generate_series(1, 9) AS n;
    PERFORM pg_temp.commit_now();
    FOR wrong IN SELECT * FROM (VALUES
        ('nothing', '{"amount": 0, "charged": 1.41}', 'top_up_amount_check'),
        ('a fee we pay', '{"fee": -100, "charged": 58.62}', 'top_up_fee_check'),
        ('a tax we pay', '{"tax": -18, "charged": 60.58}', 'top_up_tax_check'),
        ('more than the market gives', '{"rate": 84.7458, "charged": 60.40}', 'ck_top_up_rate'),
        ('no rate', '{"rate": 0}', 'WA010 top-up e0440000-0000-0000-0001-000000000001: 61.0'),
        ('a card that pays nothing', '{"charged": 0}', 'WA010 top-up e0440000-0000-0000-0001-000000000001: 0'),
        ('a card that is paid', '{"charged": -61.01, "rate": -83.8983}', 'WA010 top-up e0440000-0000-0000-0001-000000000001: -61.0'),
        ('a cent less than the rate says', '{"charged": 61.00}', 'WA010 top-up e0440000-0000-0000-0001-000000000001: 61.0'),
        ('a cent more than the rate says', '{"charged": 61.02}', 'WA010 top-up e0440000-0000-0000-0001-000000000001: 61.0'),
        ('a fee that the card does not pay', '{"charged": 59.81, "amount": 5000}', 'WA010 top-up e0440000-0000-0000-0001-000000000001: 59.8'),
        ('half a paisa', '{"amount": 5000.001}', 'WA010 top-up e0440000-0000-0000-0001-000000000001 has more decimal places'),
        ('a fee with half a paisa', '{"fee": 100.001}', 'WA010 top-up e0440000-0000-0000-0001-000000000001 has more decimal places'),
        ('a tax with half a paisa', '{"tax": 18.001}', 'WA010 top-up e0440000-0000-0000-0001-000000000001 has more decimal places'),
        ('half a cent', '{"charged": 61.005}', 'WA010 top-up e0440000-0000-0000-0001-000000000001 has more decimal places'),
        ('half a yen', '{"card_asset_key": "JPY", "charged": 61.5}', 'WA010 top-up e0440000-0000-0000-0001-000000000001 has more decimal places'),
        ('a card in a currency nobody knows', '{"card_asset_key": "XXX"}', 'top_up_card_asset_key_fkey'),
        ('a wallet nobody has', '{"wallet_id": "e0440000-0000-0000-0000-000000000099"}', 'fk_top_up_balance'),
        ('a currency the wallet does not have', '{"asset_key": "GBP"}', 'fk_top_up_balance'),
        ('an offer that is over at once', '{"held_until": "2026-12-30T10:00:00Z"}', 'ck_top_up_held'),
        ('one that begins later', '{"status": "STARTED"}', 'WA010 top-up e0440000-0000-0000-0001-000000000001 has to begin'),
        ('one that begins at a later version', '{"row_version": 2}', 'WA010 top-up e0440000-0000-0000-0001-000000000001 has to begin'),
        ('an offer with a card', '{"card_label": "Visa ····0000"}', 'ck_top_up_card'),
        ('an offer with a brand', '{"card_brand": "Visa"}', 'ck_top_up_card'),
        ('an offer with four digits', '{"card_last4": "0000"}', 'ck_top_up_card'),
        ('an offer with a country', '{"card_country": "GB"}', 'ck_top_up_card'),
        ('an offer that was started', '{"started_at": "2026-12-30T10:05:00Z"}', 'ck_top_up_card'),
        ('an offer that somebody has time for', '{"answer_by": "2026-12-30T10:15:00Z"}', 'ck_top_up_card'),
        ('an offer that the network knows', '{"rail_reference": "card_1"}', 'ck_top_up_bank'),
        ('an offer with tries', '{"tries_left": 3}', 'ck_top_up_bank'),
        ('an offer that was taken', '{"taken_at": "2026-12-30T10:05:00Z"}', 'ck_top_up_taken'),
        ('an offer that went wrong', '{"reason": "DO_NOT_HONOR"}', 'ck_top_up_reason')) AS one (what, changes, rule)
    LOOP
        PERFORM pg_temp.must_refuse(wrong.what, format('SELECT pg_temp.offer(1, 1, %L)', wrong.changes), wrong.rule);
    END LOOP;
    RAISE NOTICE 'ok: an offer costs exactly what the rate that is shown makes of it, rounded up once';

    PERFORM pg_temp.offer(1, 1);
    PERFORM pg_temp.offer(2, 2, '{"fee": 0, "tax": 0, "charged": 59.60}');
    PERFORM pg_temp.offer(3, 3, '{"amount": 5000.5, "market_rate": 0.56, "rate": 0.5543, "card_asset_key": "JPY", "charged": 9235}');
    PERFORM pg_temp.offer(4, 4, '{"market_rate": 2, "rate": 2, "card_asset_key": "GBP", "charged": 2559}');
    PERFORM pg_temp.must_refuse('a yen less', $q$SELECT pg_temp.offer(5, 5, '{"market_rate": 0.56, "rate": 0.5543, "card_asset_key": "JPY", "charged": 9233}')$q$, 'WA010 top-up');
    PERFORM pg_temp.must_refuse('a yen more', $q$SELECT pg_temp.offer(5, 5, '{"market_rate": 0.56, "rate": 0.5543, "card_asset_key": "JPY", "charged": 9235}')$q$, 'WA010 top-up');
    PERFORM pg_temp.must_refuse('a penny more than comes out exactly', $q$SELECT pg_temp.offer(5, 5, '{"market_rate": 2, "rate": 2, "card_asset_key": "GBP", "charged": 2559.01}')$q$, 'WA010 top-up');
    PERFORM pg_temp.must_refuse('the ID of another', 'SELECT pg_temp.offer(5, 1)', 'top_up_pkey');
    PERFORM pg_temp.must_refuse('a second offer for a wallet', 'SELECT pg_temp.offer(1, 5)', 'uq_top_up_offer');
    PERFORM pg_temp.commit_now();
    RAISE NOTICE 'ok: also without a fee, in a currency without cents though the wallet''s has some, and when nothing has to be rounded';

    DELETE FROM wallet.top_up WHERE top_up_id IN (pg_temp.top_up_id(2), pg_temp.top_up_id(3), pg_temp.top_up_id(4));
    PERFORM pg_temp.offer(2, 2);
    RAISE NOTICE 'ok: an offer nobody agreed to is forgotten, and a wallet has one at a time';
END $$;

-- The steps -------------------------------------------------------------------------------------

DO $$
DECLARE
    wrong RECORD;
    whole_numbers CONSTANT TEXT[] := ARRAY['4000008260000000', '4000 0082 6000 0000', '4000-0082-6000-0000', '4000008260000'];
BEGIN
    IF (SELECT count(*) FROM pg_trigger WHERE tgname IN ('top_up_is_in_the_books', 'journal_line_of_a_card_is_card_money') AND tginitdeferred) <> 2 THEN
        RAISE EXCEPTION 'FAILED: a step can be saved only after its books, or its books only after the step';
    END IF;
    RAISE NOTICE 'ok: a step of a top-up and its books are looked at together, when the transaction ends';

    -- Top-up 1: a bank that asks for a code, which is typed wrongly once.
    FOR wrong IN SELECT * FROM (VALUES
        ('no card', '{"card_label": null}', 'ck_top_up_card'),
        ('no time it was given at', '{"started_at": null}', 'ck_top_up_card'),
        ('no time to answer', '{"answer_by": null}', 'ck_top_up_card'),
        ('an offer that is over', '{"started_at": "2026-12-30T10:10:00Z"}', 'ck_top_up_card'),
        ('time that is over at once', '{"answer_by": "2026-12-30T10:05:00Z"}', 'ck_top_up_card'),
        ('a reference before the network was asked', '{"rail_reference": "card_1"}', 'ck_top_up_bank'),
        ('tries before the network was asked', '{"tries_left": 3}', 'ck_top_up_bank'),
        ('money taken at once', '{"taken_at": "2026-12-30T10:05:00Z"}', 'ck_top_up_taken'),
        ('a reason at once', '{"reason": "DO_NOT_HONOR"}', 'ck_top_up_reason'),
        ('a card without a name', '{"card_label": ""}', 'top_up_card_label_check'),
        ('a card with a long name', format('{"card_label": "%s"}', repeat('x', 65)), 'top_up_card_label_check'),
        ('no brand', '{"card_brand": ""}', 'top_up_card_brand_check'),
        ('a long brand', format('{"card_brand": "%s"}', repeat('x', 33)), 'top_up_card_brand_check'),
        ('three digits', '{"card_last4": "000"}', 'top_up_card_last4_check'),
        ('five digits', '{"card_last4": "00000"}', 'top_up_card_last4_check'),
        ('a whole card number for its last digits', '{"card_last4": "4000008260000000"}', 'top_up_card_last4_check'),
        ('letters for its last digits', '{"card_last4": "VISA"}', 'top_up_card_last4_check'),
        ('a country in one letter', '{"card_country": "G"}', 'top_up_card_country_check'),
        ('a country in three letters', '{"card_country": "GBR"}', 'top_up_card_country_check'),
        ('a country in small letters', '{"card_country": "gb"}', 'top_up_card_country_check')) AS one (what, changes, rule)
    LOOP
        PERFORM pg_temp.must_refuse(wrong.what, format('SELECT pg_temp.start(1, %L)', wrong.changes), wrong.rule);
    END LOOP;
    -- However a whole number is written, and the shortest there is.
    FOR wrong IN SELECT * FROM unnest(ARRAY['card_label', 'card_brand']) AS word, unnest(whole_numbers) AS number LOOP
        PERFORM pg_temp.must_refuse('a whole card number in ' || wrong.word, format('SELECT pg_temp.start(1, %L)', jsonb_build_object(wrong.word, 'Visa ' || wrong.number)),
            format('top_up_%s_check', wrong.word));
    END LOOP;
    PERFORM pg_temp.start(1);
    PERFORM pg_temp.commit_now();
    RAISE NOTICE 'ok: a card is given in time, and of its number only the last four digits are kept';

    FOR wrong IN SELECT * FROM (VALUES
        ('a code without a payment', 'AWAITING_CODE', '{"tries_left": 3}', 'ck_top_up_bank'),
        ('a code without a try', 'AWAITING_CODE', '{"rail_reference": "card_1", "tries_left": 0}', 'ck_top_up_bank'),
        ('a code with nothing about tries', 'AWAITING_CODE', '{"rail_reference": "card_1"}', 'ck_top_up_bank'),
        ('a code with less than no tries', 'AWAITING_CODE', '{"rail_reference": "card_1", "tries_left": -1}', 'top_up'),
        ('a payment without a reference', 'AWAITING_CODE', '{"rail_reference": "", "tries_left": 3}', 'top_up_rail_reference_check'),
        ('a payment with a long one', 'AWAITING_CODE', format('{"rail_reference": "%s", "tries_left": 3}', repeat('x', 129)), 'top_up_rail_reference_check'),
        ('a code with the money taken', 'AWAITING_CODE', '{"rail_reference": "card_1", "tries_left": 3, "taken_at": "2026-12-30T10:05:00Z"}', 'ck_top_up_taken'),
        ('a yes without a payment', 'APPROVED', '{}', 'ck_top_up_bank'),
        ('a yes with the money taken', 'APPROVED', '{"rail_reference": "card_1", "taken_at": "2026-12-30T10:05:00Z"}', 'ck_top_up_taken'),
        ('a yes with a movement', 'APPROVED', '{"rail_reference": "card_1", "movement_id": "e0440000-0000-0000-0002-000000000001"}', 'ck_top_up_added'),
        ('a no without a reason', 'NOT_TAKEN', '{}', 'ck_top_up_reason'),
        ('a no with an empty reason', 'NOT_TAKEN', '{"reason": ""}', 'top_up_reason_check'),
        ('a no with a long reason', 'NOT_TAKEN', format('{"reason": "%s"}', repeat('x', 65)), 'top_up_reason_check'),
        ('a no with the money taken', 'NOT_TAKEN', '{"reason": "DO_NOT_HONOR", "taken_at": "2026-12-30T10:05:00Z"}', 'ck_top_up_taken'),
        ('a no with tries at nothing', 'NOT_TAKEN', '{"reason": "DO_NOT_HONOR", "tries_left": 1}', 'ck_top_up_bank')) AS one (what, next, changes, rule)
    LOOP
        PERFORM pg_temp.must_refuse(wrong.what, format('SELECT pg_temp.step(1, %L, %L)', wrong.next, wrong.changes), wrong.rule);
    END LOOP;
    PERFORM pg_temp.must_refuse('a no with a card number', format($q$SELECT pg_temp.step(1, 'NOT_TAKEN', %L)$q$, jsonb_build_object('reason', number)), 'top_up_reason_check')
       FROM unnest(whole_numbers) AS number;
    PERFORM pg_temp.step(1, 'AWAITING_CODE', '{"rail_reference": "card_1", "tries_left": 3}');
    PERFORM pg_temp.commit_now();

    FOR wrong IN SELECT * FROM (VALUES
        ('a code nobody typed', 'AWAITING_CODE', '{}', 'WA010 top-up e0440000-0000-0000-0001-000000000001 is AWAITING_CODE already'),
        ('two tries at once', 'AWAITING_CODE', '{"tries_left": 1}', 'WA010 top-up e0440000-0000-0000-0001-000000000001 is AWAITING_CODE already'),
        ('a try that begins anew', 'AWAITING_CODE', '{"tries_left": 2, "since": "2026-12-30T10:06:00Z"}', 'WA010 top-up e0440000-0000-0000-0001-000000000001 is AWAITING_CODE already'),
        ('a try given back', 'AWAITING_CODE', '{"tries_left": 4}', 'WA010 top-up e0440000-0000-0000-0001-000000000001: a code that was typed'),
        ('tries forgotten', 'APPROVED', '{"tries_left": null}', 'WA010 top-up e0440000-0000-0000-0001-000000000001: a code that was typed'),
        ('another payment', 'APPROVED', '{"rail_reference": "card_2"}', 'WA010 top-up e0440000-0000-0000-0001-000000000001: what is known'),
        ('a payment forgotten', 'NOT_TAKEN', '{"rail_reference": null, "reason": "TIMED_OUT"}', 'WA010 top-up e0440000-0000-0000-0001-000000000001: what is known')) AS one (what, next, changes, rule)
    LOOP
        PERFORM pg_temp.must_refuse(wrong.what, format('SELECT pg_temp.step(1, %L, %L)', wrong.next, wrong.changes), wrong.rule);
    END LOOP;
    PERFORM pg_temp.step(1, 'AWAITING_CODE', '{"tries_left": 2}');
    PERFORM pg_temp.step(1, 'APPROVED');
    PERFORM pg_temp.commit_now();
    RAISE NOTICE 'ok: a wrong code costs one try, and the network''s payment stays the same';

    PERFORM pg_temp.must_refuse('money taken at no time', $q$SELECT pg_temp.step(1, 'TAKEN')$q$, 'ck_top_up_taken');
    PERFORM pg_temp.take(1);
    PERFORM pg_temp.commit_now();
    PERFORM pg_temp.must_refuse('money in the wallet without a movement', $q$SELECT pg_temp.step(1, 'ADDED')$q$, 'ck_top_up_added');
    PERFORM pg_temp.must_refuse('money in the wallet that was never taken',
        $q$SELECT pg_temp.step(1, 'ADDED', '{"movement_id": "e0440000-0000-0000-0002-000000000001", "taken_at": null}')$q$, 'ck_top_up_taken');
    PERFORM pg_temp.must_refuse('money on its way back that was never taken', $q$SELECT pg_temp.step(1, 'RETURNING', '{"reason": "WALLET_FROZEN", "taken_at": null}')$q$,
        'ck_top_up_taken');
    PERFORM pg_temp.must_refuse('money that goes back for no reason', $q$SELECT pg_temp.step(1, 'RETURNING')$q$, 'ck_top_up_reason');
    PERFORM pg_temp.must_refuse('money taken at another time', $q$SELECT pg_temp.step(1, 'RETURNING', '{"reason": "WALLET_FROZEN", "taken_at": "2026-12-30T10:05:02Z"}')$q$,
        'WA010 top-up e0440000-0000-0000-0001-000000000001: what is known');
    PERFORM pg_temp.put_in(1, 1, 1);
    PERFORM pg_temp.commit_now();
    IF (SELECT (status, tries_left, movement_id, row_version) FROM wallet.top_up WHERE top_up_id = pg_temp.top_up_id(1)) <> ('ADDED'::TEXT, 2, pg_temp.movement_id(1), 7) THEN
        RAISE EXCEPTION 'FAILED: the money is in the wallet, but the top-up does not say so';
    END IF;
    RAISE NOTICE 'ok: money that was taken goes into the wallet';

    -- Top-up 2: the money may not go in any more. 3 and 4: a no, at once and after the last try.
    PERFORM pg_temp.approve(2);
    PERFORM pg_temp.take(2);
    PERFORM pg_temp.step(2, 'RETURNING', '{"reason": "WALLET_FROZEN"}');
    PERFORM pg_temp.commit_now();
    PERFORM pg_temp.must_refuse('another reason in the end', $q$SELECT pg_temp.step(2, 'RETURNED', '{"reason": "WALLET_FULL"}')$q$,
        'WA010 top-up e0440000-0000-0000-0001-000000000002: what is known');
    PERFORM pg_temp.must_refuse('no reason in the end', $q$SELECT pg_temp.step(2, 'RETURNED', '{"reason": null}')$q$, 'ck_top_up_reason');
    PERFORM pg_temp.must_refuse('money back on the card that was never taken', $q$SELECT pg_temp.step(2, 'RETURNED', '{"taken_at": null}')$q$, 'ck_top_up_taken');
    PERFORM pg_temp.step(2, 'RETURNED');
    PERFORM pg_temp.book(pg_temp.top_up_id(2), '{"liabilities:wallet_card_money USD": 61.01, "assets:wallet_funds:sandbox-wallet-issuer USD": -61.01}');
    PERFORM pg_temp.offer(3, 3);
    -- There is room for long words, and a number that is too short for a card is none.
    PERFORM pg_temp.start(3, jsonb_build_object('card_label', rpad('Visa 400000826000 ', 64, 'x'), 'card_brand', rpad('Visa 400000826000 ', 32, 'x')));
    PERFORM pg_temp.step(3, 'NOT_TAKEN', jsonb_build_object('reason', rpad('DO_NOT_HONOR 400000826000 ', 64, 'x')));
    PERFORM pg_temp.offer(4, 4);
    PERFORM pg_temp.start(4, '{"card_brand": null, "card_last4": null, "card_country": null}');
    PERFORM pg_temp.step(4, 'AWAITING_CODE', jsonb_build_object('rail_reference', rpad('card_4_', 128, 'x'), 'tries_left', 1));
    PERFORM pg_temp.must_refuse('fewer tries than none', $q$SELECT pg_temp.step(4, 'NOT_TAKEN', '{"reason": "AUTHENTICATION_FAILED", "tries_left": -1}')$q$, 'top_up_tries_left_check');
    PERFORM pg_temp.step(4, 'NOT_TAKEN', '{"reason": "AUTHENTICATION_FAILED", "tries_left": 0}');
    PERFORM pg_temp.commit_now();
    RAISE NOTICE 'ok: or back to the card, and what the bank refused is never taken';
END $$;

-- No step is left out or taken back -------------------------------------------------------------

DO $$
DECLARE
    one RECORD;
    legal TEXT[] := ARRAY['OFFERED STARTED', 'STARTED AWAITING_CODE', 'STARTED APPROVED', 'STARTED NOT_TAKEN', 'AWAITING_CODE APPROVED',
        'AWAITING_CODE NOT_TAKEN', 'APPROVED TAKEN', 'TAKEN ADDED', 'TAKEN RETURNING', 'RETURNING RETURNED'];
BEGIN
    -- One top-up at each step: 11 to 15 in five wallets, 16 on its way back in the wallet of 15; 1 was added, 2 returned and 3 not taken.
    PERFORM pg_temp.offer(5, 11);
    PERFORM pg_temp.offer(6, 12);
    PERFORM pg_temp.start(12);
    PERFORM pg_temp.offer(7, 13);
    PERFORM pg_temp.start(13);
    PERFORM pg_temp.step(13, 'AWAITING_CODE', '{"rail_reference": "card_13", "tries_left": 3}');
    PERFORM pg_temp.offer(8, 14);
    PERFORM pg_temp.approve(14);
    PERFORM pg_temp.offer(9, 16);
    PERFORM pg_temp.approve(16);
    PERFORM pg_temp.take(16);
    PERFORM pg_temp.step(16, 'RETURNING', '{"reason": "WALLET_FULL"}');
    PERFORM pg_temp.offer(9, 15);
    PERFORM pg_temp.approve(15);
    PERFORM pg_temp.take(15);
    PERFORM pg_temp.commit_now();
    RAISE NOTICE 'ok: while money is on its way back, another card can be given';

    FOR one IN
        SELECT a.top_up_id, right(a.top_up_id::TEXT, 2)::INTEGER AS t, a.status AS from_step, b.status AS to_step
          FROM wallet.top_up a
         CROSS JOIN (SELECT DISTINCT status FROM wallet.top_up) b
         WHERE a.top_up_id <> pg_temp.top_up_id(4)
    LOOP
        IF one.from_step = one.to_step THEN
            PERFORM pg_temp.must_refuse('the same step again', format('SELECT pg_temp.step(%s, %L)', one.t, one.to_step),
                format('WA010 top-up %s is %s already', one.top_up_id, one.from_step));
        ELSIF one.from_step || ' ' || one.to_step <> ALL (legal) THEN
            PERFORM pg_temp.must_refuse('a step that is not the next', format('SELECT pg_temp.step(%s, %L)', one.t, one.to_step),
                format('WA010 top-up %s cannot go from %s to %s', one.top_up_id, one.from_step, one.to_step));
        END IF;
    END LOOP;
    IF (SELECT count(DISTINCT status) FROM wallet.top_up) <> 9 THEN
        RAISE EXCEPTION 'FAILED: not every step was tried';
    END IF;
    RAISE NOTICE 'ok: no step is left out, taken back or done twice';

    PERFORM pg_temp.must_refuse('a step nobody knows', $q$SELECT pg_temp.step(11, 'LOST')$q$, 'WA010 top-up');
    ALTER TABLE wallet.top_up DISABLE TRIGGER top_up_guard;
    PERFORM pg_temp.must_refuse('a step nobody knows, with nobody to say what comes next', $q$SELECT pg_temp.start(11, '{"status": "LOST", "rail_reference": "card_11"}')$q$, 'top_up_status_check');
    ALTER TABLE wallet.top_up ENABLE TRIGGER top_up_guard;

    -- One card under way for each wallet, at each step on the way.
    FOR one IN SELECT * FROM (VALUES (6, 26, 'STARTED'), (7, 27, 'AWAITING_CODE'), (8, 28, 'APPROVED'), (9, 29, 'TAKEN')) AS under_way (n, t, step) LOOP
        PERFORM pg_temp.offer(one.n, one.t);
        PERFORM pg_temp.must_refuse('a second card while one is ' || one.step, format('SELECT pg_temp.start(%s)', one.t), 'uq_top_up_under_way');
    END LOOP;
    PERFORM pg_temp.offer(1, 21);
    PERFORM pg_temp.start(21);
    PERFORM pg_temp.must_refuse('the payment of another', $q$SELECT pg_temp.step(21, 'APPROVED', '{"rail_reference": "card_14"}')$q$, 'top_up_rail_reference_key');
    PERFORM pg_temp.must_refuse('a movement nobody made', $q$SELECT pg_temp.step(15, 'ADDED', '{"movement_id": "e0440000-0000-0000-0002-000000000099"}')$q$, 'top_up_movement_id_fkey');
    PERFORM pg_temp.must_refuse('the movement of another', $q$SELECT pg_temp.step(15, 'ADDED', '{"movement_id": "e0440000-0000-0000-0002-000000000001"}')$q$, 'top_up_movement_id_key');
    PERFORM pg_temp.commit_now();
    RAISE NOTICE 'ok: a wallet has one card under way, and each has a payment and a movement of its own';
END $$;

-- What was agreed to stays ----------------------------------------------------------------------

DO $$
DECLARE
    change TEXT;
BEGIN
    FOREACH change IN ARRAY ARRAY['{"top_up_id": "e0440000-0000-0000-0001-000000000099"}', '{"wallet_id": "e0440000-0000-0000-0000-000000000002"}',
        '{"asset_key": "GBP"}', '{"amount": 4999}', '{"fee": 99}', '{"tax": 17}', '{"market_rate": 85}', '{"rate": 83}', '{"card_asset_key": "GBP"}',
        '{"charged": 61}', '{"offered_at": "2026-12-30T09:59:00Z"}', '{"held_until": "2026-12-30T10:11:00Z"}'] LOOP
        PERFORM pg_temp.must_refuse('another offer: ' || change, format('SELECT pg_temp.start(11, %L)', change), 'WA010 top-up e0440000-0000-0000-0001-000000000011: what was offered');
    END LOOP;
    FOREACH change IN ARRAY ARRAY['{"card_label": "Visa ····0001"}', '{"card_brand": "Mastercard"}', '{"card_last4": "0001"}', '{"card_country": "US"}', '{"card_country": null}',
        '{"started_at": "2026-12-30T10:06:00Z"}', '{"answer_by": "2026-12-30T10:16:00Z"}'] LOOP
        PERFORM pg_temp.must_refuse('another card: ' || change, format($q$SELECT pg_temp.step(12, 'APPROVED', '{"rail_reference": "card_12"}'::JSONB || %L)$q$, change),
            'WA010 top-up e0440000-0000-0000-0001-000000000012: the card stays');
    END LOOP;
    PERFORM pg_temp.must_refuse('a step over somebody else''s', $q$SELECT pg_temp.start(11, '{"row_version": 1}')$q$, 'WA010 top-up e0440000-0000-0000-0001-000000000011 was changed');
    PERFORM pg_temp.must_refuse('a step over one that never was', $q$SELECT pg_temp.start(11, '{"row_version": 3}')$q$, 'WA010 top-up e0440000-0000-0000-0001-000000000011 was changed');
    RAISE NOTICE 'ok: neither the offer nor the card changes, and no step is saved over another';

    PERFORM pg_temp.must_refuse('a card forgotten that is ' || status, format('DELETE FROM wallet.top_up WHERE top_up_id = %L', top_up_id),
            format('WA010 top-up %s is kept, because a card was given', top_up_id))
       FROM wallet.top_up WHERE status <> 'OFFERED';
    ALTER TABLE wallet.send_back DROP CONSTRAINT send_back_top_up_id_fkey; -- which came with 045
    PERFORM pg_temp.must_refuse('all of them emptied', 'TRUNCATE wallet.top_up', 'LG003 wallet.top_up is');
    RAISE NOTICE 'ok: what a card was given for is kept';
END $$;

-- The books say what happened -------------------------------------------------------------------

DO $$
DECLARE
    taken TEXT := 'SELECT pg_temp.take(14, %L)';
    one RECORD;
BEGIN
    FOR one IN SELECT * FROM (VALUES
        ('money taken that is in no books', '{}'),
        ('less than was taken', '{"assets:wallet_funds:sandbox-wallet-issuer USD": 61, "liabilities:wallet_card_money USD": -61}'),
        ('money taken from us', '{"assets:wallet_funds:sandbox-wallet-issuer USD": -61.01, "liabilities:wallet_card_money USD": 61.01}'),
        ('money taken in another currency', '{"assets:wallet_funds:sandbox-wallet-issuer GBP": 61.01, "liabilities:wallet_card_money GBP": -61.01}'),
        ('money taken in another currency too', '{"assets:wallet_funds:sandbox-wallet-issuer USD": 61.01, "liabilities:wallet_card_money USD": -61.01,
            "assets:wallet_funds:sandbox-wallet-issuer GBP": 1, "liabilities:wallet_card_money GBP": -1}'),
        ('money taken that is ours', '{"assets:wallet_funds:sandbox-wallet-issuer USD": 61.01, "revenue:wallet_fees USD": -61.01}'),
        ('a fee before the money is in the wallet', '{"assets:wallet_funds:sandbox-wallet-issuer USD": 61.01, "liabilities:wallet_card_money USD": -61.01,
            "assets:receivable_from_wallet_issuer:sandbox-wallet-issuer INR": 100, "revenue:wallet_fees INR": -100}'),
        ('a tax before the money is in the wallet', '{"assets:wallet_funds:sandbox-wallet-issuer USD": 61.01, "liabilities:wallet_card_money USD": -61.01,
            "assets:receivable_from_wallet_issuer:sandbox-wallet-issuer INR": 18, "liabilities:wallet_gst_payable INR": -18}')) AS wrong (what, lines)
    LOOP
        PERFORM pg_temp.commit_must_refuse(one.what, format(taken, one.lines), 'WA010 top-up e0440000-0000-0000-0001-000000000014 is TAKEN, but the books say');
    END LOOP;
    PERFORM pg_temp.commit_must_refuse('money taken twice',
        $q$SELECT pg_temp.take(14), pg_temp.book(pg_temp.top_up_id(14), '{"assets:wallet_funds:sandbox-wallet-issuer USD": 61.01, "liabilities:wallet_card_money USD": -61.01}')$q$,
        'WA010 top-up e0440000-0000-0000-0001-000000000014 is TAKEN, but the books say');
    PERFORM pg_temp.commit_must_refuse('money in the books that was not taken',
        $q$SELECT pg_temp.book(pg_temp.top_up_id(14), '{"assets:wallet_funds:sandbox-wallet-issuer USD": 61.01, "liabilities:wallet_card_money USD": -61.01}')$q$,
        'WA010 top-up e0440000-0000-0000-0001-000000000014 is APPROVED, but the books say');
    RAISE NOTICE 'ok: what was taken from a card is owed to its owner, exactly';

    FOR one IN SELECT * FROM (VALUES
        ('money in the wallet and still owed for the card', '{"liabilities:wallet_card_money USD": 0, "assets:wallet_funds:sandbox-wallet-issuer USD": 0}'),
        ('money in the wallet and partly owed for the card', '{"liabilities:wallet_card_money USD": 61, "assets:wallet_funds:sandbox-wallet-issuer USD": -61}'),
        ('money in the wallet without our fee', '{"revenue:wallet_fees INR": 0, "assets:receivable_from_wallet_issuer:sandbox-wallet-issuer INR": 18}'),
        ('money in the wallet with a higher fee', '{"revenue:wallet_fees INR": -101, "assets:receivable_from_wallet_issuer:sandbox-wallet-issuer INR": 119}'),
        ('money in the wallet without the tax', '{"liabilities:wallet_gst_payable INR": 0, "assets:receivable_from_wallet_issuer:sandbox-wallet-issuer INR": 100}'),
        ('money in the wallet with the tax as our fee', '{"revenue:wallet_fees INR": -118, "liabilities:wallet_gst_payable INR": 0}')) AS wrong (what, lines)
    LOOP
        PERFORM pg_temp.commit_must_refuse(one.what, format('SELECT pg_temp.put_in(9, 15, 1, %L)', one.lines),
            'WA010 top-up e0440000-0000-0000-0001-000000000015 is ADDED, but the books say');
    END LOOP;
    PERFORM pg_temp.commit_must_refuse('less in the wallet than was agreed', 'SELECT pg_temp.put_in(9, 15, 1, p_change => 4999)', 'WA010 top-up e0440000-0000-0000-0001-000000000015: its movement');
    PERFORM pg_temp.commit_must_refuse('money in the wallet of somebody else', 'SELECT pg_temp.put_in(8, 15, 1)', 'WA010 top-up e0440000-0000-0000-0001-000000000015: its movement');
    PERFORM pg_temp.put_in(1, 21, 2) FROM pg_temp.step(21, 'APPROVED', '{"rail_reference": "card_21"}'), pg_temp.take(21);
    PERFORM pg_temp.put_in(9, 15, 1);
    PERFORM pg_temp.commit_now();
    ALTER TABLE wallet.movement DISABLE TRIGGER movement_append_only;
    ALTER TABLE wallet.movement DROP CONSTRAINT ck_movement_kind;
    INSERT INTO wallet.balance (wallet_id, asset_key, issuer, amount, movement_count, row_version) VALUES (pg_temp.id(9), 'GBP', 'sandbox-wallet-issuer', 0, 0, 1);
    FOR one IN SELECT * FROM unnest(ARRAY[$q$kind = 'PAYMENT'$q$, $q$asset_key = 'GBP'$q$]) AS other LOOP
        PERFORM pg_temp.commit_must_refuse('a movement that says it is something else: ' || one.other,
            format($q$WITH other AS (UPDATE wallet.movement SET %s WHERE movement_id = pg_temp.movement_id(15) RETURNING 1)
                      SELECT pg_temp.book(pg_temp.movement_id(15), '{"liabilities:wallet_gst_payable INR": 1, "assets:receivable_from_wallet_issuer:sandbox-wallet-issuer INR": -1}') FROM other$q$,
                one.other),
            'WA010 top-up e0440000-0000-0000-0001-000000000015: its movement');
    END LOOP;
    RAISE NOTICE 'ok: with the money in the wallet, nothing is owed for the card any more, and our fee and its tax are in the books';

    PERFORM pg_temp.commit_must_refuse('money given back that is still owed', $q$SELECT pg_temp.step(16, 'RETURNED')$q$, 'WA010 top-up e0440000-0000-0000-0001-000000000016 is RETURNED, but the books say');
    PERFORM pg_temp.commit_must_refuse('money given back that is still on its way',
        $q$SELECT pg_temp.book(pg_temp.top_up_id(16), '{"liabilities:wallet_card_money USD": 61.01, "assets:wallet_funds:sandbox-wallet-issuer USD": -61.01}')$q$,
        'WA010 top-up e0440000-0000-0000-0001-000000000016 is RETURNING, but the books say');
    PERFORM pg_temp.commit_must_refuse('a fee for money that went back',
        $q$SELECT pg_temp.book(pg_temp.top_up_id(2), '{"revenue:wallet_fees INR": -100, "assets:receivable_from_wallet_issuer:sandbox-wallet-issuer INR": 100}')$q$,
        'WA010 top-up e0440000-0000-0000-0001-000000000002 is RETURNED, but the books say');
    RAISE NOTICE 'ok: money that went back is not owed any more, and costs nothing';

    FOR one IN SELECT * FROM unnest(ARRAY['liabilities:wallet_card_money', 'revenue:wallet_fees', 'liabilities:wallet_gst_payable']) AS account LOOP
        PERFORM pg_temp.commit_must_refuse('an entry of nobody''s on ' || one.account,
            format($q$SELECT pg_temp.book(NULL, '{"%s INR": -1, "assets:wallet_funds:sandbox-wallet-issuer INR": 1}')$q$, one.account), 'WA010 only money that is added with a card');
    END LOOP;
    PERFORM pg_temp.commit_must_refuse('an entry that belongs to nothing',
        $q$SELECT pg_temp.book(pg_temp.top_up_id(99), '{"liabilities:gst_payable INR": -1, "assets:wallet_funds:sandbox-wallet-issuer INR": 1}')$q$, 'LG004 journal entry');
    PERFORM pg_temp.book(pg_temp.movement_id(1), '{"liabilities:gst_payable INR": -1, "assets:wallet_funds:sandbox-wallet-issuer INR": 1}');
    PERFORM pg_temp.commit_now();
    RAISE NOTICE 'ok: an entry may belong to a top-up, and nothing else touches what is owed for cards or earned with them';
END $$;

ROLLBACK;
