-- Constraint tests for 045_wallet_send_back. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/045_wallet_send_back_constraints.sql

BEGIN;

INSERT INTO gateway.asset (asset_key, kind, code, network, scale, network_fee_asset_key, name) VALUES
    ('INR', 'FIAT', 'INR', NULL, 2, NULL, 'Indian Rupee'),
    ('USD', 'FIAT', 'USD', NULL, 2, NULL, 'US Dollar'),
    ('GBP', 'FIAT', 'GBP', NULL, 2, NULL, 'Pound Sterling'),
    ('JPY', 'FIAT', 'JPY', NULL, 0, NULL, 'Yen'),
    ('IDR', 'FIAT', 'IDR', NULL, 2, NULL, 'Rupiah')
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

-- The ID of wallet n, of top-up t and its movement, and of sending back s and its movement.
CREATE FUNCTION pg_temp.id(part INTEGER, n INTEGER) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$
    SELECT format('e0450000-0000-0000-%s-%s', lpad(part::TEXT, 4, '0'), lpad(n::TEXT, 12, '0'))::UUID $$;
CREATE FUNCTION pg_temp.wallet_id(n INTEGER) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$ SELECT pg_temp.id(0, n) $$;
CREATE FUNCTION pg_temp.top_up_id(t INTEGER) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$ SELECT pg_temp.id(1, t) $$;
CREATE FUNCTION pg_temp.added_id(t INTEGER) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$ SELECT pg_temp.id(2, t) $$;
CREATE FUNCTION pg_temp.back_id(s INTEGER) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$ SELECT pg_temp.id(3, s) $$;
CREATE FUNCTION pg_temp.sent_id(s INTEGER) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$ SELECT pg_temp.id(4, s) $$;

-- Papers p of whoever has wallet n, waiting for staff, and what became of them.
CREATE FUNCTION pg_temp.send_papers(n INTEGER, p INTEGER, p_findings TEXT[] DEFAULT '{}') RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.person_check (
        check_id, wallet_id, status, passport, visa, provider, reference, person_reference, person_name, nationality, visa_until, findings, sent_at, since)
    VALUES (pg_temp.id(5, p), pg_temp.wallet_id(n), 'UNDER_REVIEW', 'XXXX0001', 'XXXX0030', 'a-company', 'check-' || p, 'person-' || n, 'Maya Testperson',
            'UTO', '2027-01-29', p_findings, '2026-12-30T10:00:00Z', '2026-12-30T10:00:00Z');
$$;
CREATE FUNCTION pg_temp.decide(p INTEGER, p_status TEXT) RETURNS VOID LANGUAGE sql AS $$
    UPDATE wallet.person_check SET status = p_status, since = CASE p_status WHEN 'REPLACED' THEN '2027-01-30T10:00:00Z' ELSE '2026-12-30T10:00:00Z' END::TIMESTAMPTZ
     WHERE check_id = pg_temp.id(5, p);
    INSERT INTO wallet.holder_action (wallet_id, sequence, action, reviewer, reason, check_id, occurred_at)
    SELECT wallet_id, 1 + (SELECT count(*) FROM wallet.holder_action a WHERE a.wallet_id = c.wallet_id),
           CASE p_status WHEN 'APPROVED' THEN 'PAPERS_APPROVED' WHEN 'REJECTED' THEN 'PAPERS_REJECTED' ELSE 'APPROVAL_REVOKED' END, 'asha', 'Saw both papers', check_id, since
      FROM wallet.person_check c WHERE check_id = pg_temp.id(5, p) AND p_status <> 'REPLACED';
$$;

-- The wallet of somebody who signed up, with an empty balance in rupees. Its papers, when there are any, have the wallet's number.
CREATE FUNCTION pg_temp.open_wallet(n INTEGER) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.wallet (wallet_id, opened_at) VALUES (pg_temp.wallet_id(n), '2026-12-30T10:00:00Z');
    INSERT INTO wallet.holder (wallet_id, address, password_hash, signed_up_at)
    VALUES (pg_temp.wallet_id(n), 'visitor-' || n || '@example.com', 'pbkdf2-sha256:600000:' || repeat('s', 22) || ':' || repeat('h', 43), '2026-12-30T10:00:00Z');
    INSERT INTO wallet.balance (wallet_id, asset_key, issuer, amount, movement_count, row_version)
    VALUES (pg_temp.wallet_id(n), 'INR', 'sandbox-wallet-issuer', 0, 0, 1);
$$;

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

-- The next movement of wallet n, and the balance it makes. When it was made matters only for a visa.
CREATE FUNCTION pg_temp.move(n INTEGER, p_id UUID, p_kind TEXT, p_change NUMERIC, p_at TIMESTAMPTZ DEFAULT '2026-12-30T10:05:00Z') RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.movement (movement_id, wallet_id, asset_key, number, kind, change, balance_after, description, request_id, occurred_at)
    SELECT p_id, wallet_id, asset_key, movement_count + 1, p_kind, p_change, amount + p_change, 'Visa ····0000', p_id::TEXT, p_at
      FROM wallet.balance WHERE wallet_id = pg_temp.wallet_id(n);
    UPDATE wallet.balance SET amount = amount + p_change, movement_count = movement_count + 1, row_version = row_version + 1 WHERE wallet_id = pg_temp.wallet_id(n);
$$;

-- What a card put into wallet n with top-up t, step by step as the gateway does it, without a fee.
CREATE FUNCTION pg_temp.add(n INTEGER, t INTEGER, p_amount NUMERIC, p_card TEXT, p_charged NUMERIC, p_rate NUMERIC) RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    here CONSTANT UUID := pg_temp.top_up_id(t);
    card_money CONSTANT TEXT := 'liabilities:wallet_card_money ' || p_card;
    card_funds CONSTANT TEXT := 'assets:wallet_funds:sandbox-wallet-issuer ' || p_card;
BEGIN
    INSERT INTO wallet.top_up (
        top_up_id, wallet_id, asset_key, amount, fee, tax, market_rate, rate, card_asset_key, charged, offered_at, held_until, status, since, row_version)
    VALUES (here, pg_temp.wallet_id(n), 'INR', p_amount, 0, 0, p_rate, p_rate, p_card, p_charged, '2026-12-30T10:00:00Z', '2026-12-30T10:10:00Z', 'OFFERED',
            '2026-12-30T10:00:00Z', 1);
    UPDATE wallet.top_up SET status = 'STARTED', card_label = 'Visa ····0000', started_at = '2026-12-30T10:05:00Z', answer_by = '2026-12-30T10:15:00Z', row_version = 2
     WHERE top_up_id = here;
    UPDATE wallet.top_up SET status = 'APPROVED', rail_reference = 'card_' || t, row_version = 3 WHERE top_up_id = here;
    UPDATE wallet.top_up SET status = 'TAKEN', taken_at = '2026-12-30T10:05:01Z', row_version = 4 WHERE top_up_id = here;
    PERFORM pg_temp.book(here, jsonb_build_object(card_funds, p_charged, card_money, -p_charged));
    PERFORM pg_temp.move(n, pg_temp.added_id(t), 'MONEY_ADDED', p_amount);
    UPDATE wallet.top_up SET status = 'ADDED', movement_id = pg_temp.added_id(t), row_version = 5 WHERE top_up_id = here;
    PERFORM pg_temp.book(pg_temp.added_id(t), jsonb_build_object(
        'assets:wallet_funds:sandbox-wallet-issuer INR', p_amount, 'liabilities:wallet_balances INR', -p_amount, card_money, p_charged, card_funds, -p_charged));
END $$;

-- Sending back s for top-up t of wallet n: 5,000 rupees, for which the card gets 58.41 dollars. The columns named in p_other get another
-- value. Each is offered alone unless p_other says otherwise.
CREATE FUNCTION pg_temp.offer(n INTEGER, t INTEGER, s INTEGER, p_other JSONB DEFAULT '{}') RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.send_back
    SELECT (jsonb_populate_record(NULL::wallet.send_back, jsonb_build_object(
        'send_back_id', pg_temp.back_id(s), 'offer_id', pg_temp.id(6, s), 'wallet_id', pg_temp.wallet_id(n), 'top_up_id', pg_temp.top_up_id(t),
        'asset_key', 'INR', 'amount', 5000, 'market_rate', 84.74576271, 'rate', 85.5933, 'card_asset_key', 'USD', 'returned', 58.41,
        'offered_at', '2026-12-30T10:20:00Z', 'held_until', '2026-12-30T10:30:00Z', 'status', 'OFFERED', 'since', '2026-12-30T10:20:00Z',
        'row_version', 1) || p_other)).*;
$$;

-- The next step of sending back s: these columns get these values, and the version goes up by one.
CREATE FUNCTION pg_temp.step(s INTEGER, p_status TEXT, p_changes JSONB DEFAULT '{}') RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    kept wallet.send_back;
    made wallet.send_back;
BEGIN
    SELECT * INTO STRICT kept FROM wallet.send_back WHERE send_back_id = pg_temp.back_id(s);
    made := jsonb_populate_record(kept, jsonb_build_object('status', p_status, 'row_version', kept.row_version + 1) || p_changes);
    UPDATE wallet.send_back SET (
        send_back_id, offer_id, wallet_id, top_up_id, asset_key, amount, market_rate, rate, card_asset_key, returned, offered_at, held_until, status,
        since, movement_id, row_version)
        = ROW (made.*)
     WHERE send_back_id = pg_temp.back_id(s);
END $$;

-- What the gateway does when somebody agrees: the money leaves the wallet and is owed in the card's currency. The lines named in p_lines get
-- another amount.
CREATE FUNCTION pg_temp.take_out(n INTEGER, s INTEGER, p_changes JSONB DEFAULT '{}', p_lines JSONB DEFAULT '{}', p_kind TEXT DEFAULT 'SENT_BACK', p_less NUMERIC DEFAULT 0)
    RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    kept wallet.send_back;
BEGIN
    SELECT * INTO STRICT kept FROM wallet.send_back WHERE send_back_id = pg_temp.back_id(s);
    PERFORM pg_temp.move(n, pg_temp.sent_id(s), p_kind, p_less - kept.amount);
    PERFORM pg_temp.step(s, 'RETURNING', jsonb_build_object('movement_id', pg_temp.sent_id(s), 'since', '2026-12-30T10:25:00Z') || p_changes);
    PERFORM pg_temp.book(pg_temp.sent_id(s), jsonb_build_object(
        'liabilities:wallet_balances INR', kept.amount - p_less, 'assets:wallet_funds:sandbox-wallet-issuer INR', p_less - kept.amount,
        'liabilities:wallet_card_money ' || kept.card_asset_key, -kept.returned,
        'assets:wallet_funds:sandbox-wallet-issuer ' || kept.card_asset_key, kept.returned) || p_lines);
END $$;

-- The card has it.
CREATE FUNCTION pg_temp.give_back(s INTEGER, p_lines JSONB DEFAULT '{"liabilities:wallet_card_money USD": 58.41, "assets:wallet_funds:sandbox-wallet-issuer USD": -58.41}')
    RETURNS VOID LANGUAGE sql AS $$
    SELECT pg_temp.step(s, 'RETURNED', '{"since": "2026-12-30T10:25:01Z"}');
    SELECT pg_temp.book(pg_temp.back_id(s), p_lines);
$$;

-- Offers ----------------------------------------------------------------------------------------

DO $$
DECLARE
    -- What is wrong with an offer, and the rule that says so.
    wrong RECORD;
    not_worth CONSTANT TEXT := 'is not what';
    not_from_a_card CONSTANT TEXT := 'WA011 sending back e0450000-0000-0000-0003-000000000001: no card put such money';
BEGIN
    PERFORM pg_temp.open_wallet(n), pg_temp.send_papers(n, n), pg_temp.decide(n, 'APPROVED') FROM generate_series(1, 5) AS n;
    -- Wallet 1 has what three cards paid: dollars, yen and rupiah. 2 to 4 have 5,000 rupees for dollars each.
    PERFORM pg_temp.add(1, 1, 5000, 'USD', 61.01, 81.9605);
    PERFORM pg_temp.add(1, 2, 5000, 'JPY', 9027, 0.5539);
    PERFORM pg_temp.add(1, 3, 5000, 'IDR', 961538.47, 0.0052);
    PERFORM pg_temp.add(n, n + 10, 5000, 'USD', 61.01, 81.9605) FROM generate_series(2, 4) AS n;
    PERFORM pg_temp.commit_now();

    FOR wrong IN SELECT * FROM (VALUES
        ('a card that gets nothing', '{"amount": 0.85, "returned": 0}', 'send_back_returned_check'),
        ('a card that pays', '{"returned": -58.41}', not_worth),
        ('no market', '{"market_rate": 0}', 'send_back_market_rate_check'),
        ('more than the market gives', '{"market_rate": 85.5934}', 'ck_send_back_rate'),
        ('a cent more than it is worth', '{"returned": 58.42}', 'WA011 sending back e0450000-0000-0000-0003-000000000001: 58.42'),
        ('a cent less than it is worth', '{"returned": 58.40}', not_worth),
        ('a cent less when nothing has to be rounded', '{"market_rate": 100, "rate": 100, "returned": 49.99}', not_worth),
        ('nothing out of the wallet', '{"amount": 0}', not_worth),
        ('a paisa less than the card gets', '{"amount": 85.58, "returned": 1}', not_worth),
        ('half a paisa', '{"amount": 4999.995}', 'WA011 sending back e0450000-0000-0000-0003-000000000001 has more decimal places'),
        ('half a cent', '{"returned": 58.415}', 'WA011 sending back e0450000-0000-0000-0003-000000000001 has more decimal places'),
        ('an offer that is over at once', '{"held_until": "2026-12-30T10:20:00Z"}', 'ck_send_back_held'),
        ('one that is on its way already', '{"status": "RETURNING"}', 'WA011 sending back e0450000-0000-0000-0003-000000000001 has to begin'),
        ('one that begins at a later version', '{"row_version": 2}', 'WA011 sending back e0450000-0000-0000-0003-000000000001 has to begin'),
        ('an offer that has a movement', '{"movement_id": "e0450000-0000-0000-0002-000000000001"}', 'ck_send_back_movement'),
        ('money of nobody''s card', '{"top_up_id": "e0450000-0000-0000-0001-000000000099"}', not_from_a_card),
        ('money of somebody else''s card', '{"top_up_id": "e0450000-0000-0000-0001-000000000012"}', not_from_a_card),
        ('a currency the card did not pay in', '{"card_asset_key": "GBP"}', not_from_a_card),
        ('a currency the wallet does not have', '{"asset_key": "USD"}', not_from_a_card)) AS one (what, changes, rule)
    LOOP
        PERFORM pg_temp.must_refuse(wrong.what, format('SELECT pg_temp.offer(1, 1, 1, %L)', wrong.changes), wrong.rule);
    END LOOP;
    RAISE NOTICE 'ok: a card is offered exactly what the rate that is shown makes of the money, for money it paid';

    -- When a card would get more than it paid, less leaves the wallet: just enough, to the paisa.
    PERFORM pg_temp.must_refuse('a paisa more than the card needs', $q$SELECT pg_temp.offer(1, 3, 1, '{"card_asset_key": "IDR", "market_rate": 0.0049, "rate": 0.0050, "returned": 961538.47, "amount": 4807.71}')$q$, not_worth);
    PERFORM pg_temp.offer(1, 3, 1, '{"card_asset_key": "IDR", "market_rate": 0.0049, "rate": 0.0050, "returned": 961538.47, "amount": 4807.70}');
    PERFORM pg_temp.must_refuse('a yen less than it is worth', $q$SELECT pg_temp.offer(1, 2, 2, '{"card_asset_key": "JPY", "market_rate": 0.5594, "rate": 0.5650, "returned": 8848}')$q$, not_worth);
    PERFORM pg_temp.must_refuse('half a yen', $q$SELECT pg_temp.offer(1, 2, 2, '{"card_asset_key": "JPY", "market_rate": 0.5594, "rate": 0.5650, "returned": 8849.5}')$q$, 'has more decimal places');
    PERFORM pg_temp.offer(1, 2, 2, '{"card_asset_key": "JPY", "market_rate": 0.5594, "rate": 0.5650, "returned": 8849}');
    PERFORM pg_temp.offer(1, 1, 3, '{"market_rate": 80, "rate": 80, "returned": 62.5}');
    PERFORM pg_temp.commit_now();
    RAISE NOTICE 'ok: also in a currency without cents or with very small ones, and when nothing has to be rounded';

    PERFORM pg_temp.must_refuse('the ID of another', 'SELECT pg_temp.offer(2, 12, 1)', 'send_back_pkey');
    PERFORM pg_temp.must_refuse('a second offer for the same card', 'SELECT pg_temp.offer(1, 1, 4)', 'uq_send_back_offer');
    DELETE FROM wallet.send_back WHERE wallet_id = pg_temp.wallet_id(1);
    RAISE NOTICE 'ok: an offer nobody agreed to is forgotten, and what a card paid is offered once at a time';

    -- What was taken from a card but did not go into a wallet is not in the wallet to be sent back.
    INSERT INTO wallet.top_up (top_up_id, wallet_id, asset_key, amount, fee, tax, market_rate, rate, card_asset_key, charged, offered_at, held_until, status, since, row_version)
    VALUES (pg_temp.top_up_id(50), pg_temp.wallet_id(5), 'INR', 5000, 0, 0, 84.7457, 81.9605, 'USD', 61.01, '2026-12-30T10:00:00Z', '2026-12-30T10:10:00Z', 'OFFERED', '2026-12-30T10:00:00Z', 1);
    PERFORM pg_temp.must_refuse('money that no card has paid yet', 'SELECT pg_temp.offer(5, 50, 1)', not_from_a_card);
    DELETE FROM wallet.top_up WHERE top_up_id = pg_temp.top_up_id(50);
    PERFORM pg_temp.commit_now();
END $$;

-- The steps -------------------------------------------------------------------------------------

DO $$
DECLARE
    change TEXT;
    one RECORD;
BEGIN
    IF (SELECT count(*) FROM pg_trigger WHERE tgname IN ('send_back_is_in_the_books', 'movement_goes_back_to_a_card') AND tginitdeferred) <> 2 THEN
        RAISE EXCEPTION 'FAILED: a step or a movement can be saved only after its books';
    END IF;
    RAISE NOTICE 'ok: a step of a sending back, its movement and its books are looked at together, when the transaction ends';

    -- Sending back 12 stays an offer, 13 is on its way, and 14 has arrived.
    PERFORM pg_temp.offer(n, n + 10, n + 10) FROM generate_series(2, 4) AS n;
    PERFORM pg_temp.take_out(3, 13);
    PERFORM pg_temp.take_out(4, 14);
    PERFORM pg_temp.give_back(14);
    PERFORM pg_temp.commit_now();
    IF (SELECT array_agg((status, row_version)::TEXT ORDER BY send_back_id) FROM wallet.send_back) <> ARRAY['(OFFERED,1)', '(RETURNING,2)', '(RETURNED,3)']
       OR (SELECT array_agg(amount ORDER BY wallet_id) FROM wallet.balance WHERE wallet_id IN (pg_temp.wallet_id(2), pg_temp.wallet_id(3), pg_temp.wallet_id(4))) <> ARRAY[5000, 0, 0]::NUMERIC[] THEN
        RAISE EXCEPTION 'FAILED: the money did not leave the wallets';
    END IF;
    RAISE NOTICE 'ok: once somebody agrees, the money leaves the wallet, and then the card has it';

    FOR one IN
        SELECT a.send_back_id, right(a.send_back_id::TEXT, 2)::INTEGER AS s, a.status AS from_step, b.status AS to_step
          FROM wallet.send_back a CROSS JOIN wallet.send_back b
    LOOP
        IF (one.from_step, one.to_step) NOT IN (('OFFERED', 'RETURNING'), ('RETURNING', 'RETURNED')) THEN
            PERFORM pg_temp.must_refuse('a step that is not the next', format('SELECT pg_temp.step(%s, %L)', one.s, one.to_step),
                format('WA011 sending back %s cannot go from %s to %s', one.send_back_id, one.from_step, one.to_step));
        END IF;
    END LOOP;
    PERFORM pg_temp.must_refuse('a step nobody knows', $q$SELECT pg_temp.step(12, 'LOST')$q$, 'WA011 sending back');
    ALTER TABLE wallet.send_back DISABLE TRIGGER send_back_guard;
    PERFORM pg_temp.must_refuse('a step nobody knows, with nobody to say what comes next', $q$SELECT pg_temp.step(13, 'LOST')$q$, 'send_back_status_check');
    ALTER TABLE wallet.send_back ENABLE TRIGGER send_back_guard;
    RAISE NOTICE 'ok: no step is left out, taken back or done twice';

    FOREACH change IN ARRAY ARRAY['{"send_back_id": "e0450000-0000-0000-0003-000000000099"}', '{"offer_id": "e0450000-0000-0000-0003-000000000099"}',
        '{"wallet_id": "e0450000-0000-0000-0000-000000000003"}', '{"top_up_id": "e0450000-0000-0000-0001-000000000001"}', '{"asset_key": "GBP"}', '{"amount": 4999}',
        '{"market_rate": 85}', '{"rate": 86}', '{"card_asset_key": "GBP"}', '{"returned": 58}', '{"offered_at": "2026-12-30T10:19:00Z"}', '{"held_until": "2026-12-30T10:31:00Z"}'] LOOP
        PERFORM pg_temp.must_refuse('another offer: ' || change, format('SELECT pg_temp.take_out(2, 12, %L)', change),
            'WA011 sending back e0450000-0000-0000-0003-000000000012: what was offered never changes');
    END LOOP;
    PERFORM pg_temp.must_refuse('a step over somebody else''s', $q$SELECT pg_temp.take_out(2, 12, '{"row_version": 1}')$q$, 'WA011 sending back e0450000-0000-0000-0003-000000000012 was changed');
    PERFORM pg_temp.must_refuse('a step over one that never was', $q$SELECT pg_temp.take_out(2, 12, '{"row_version": 3}')$q$, 'WA011 sending back e0450000-0000-0000-0003-000000000012 was changed');
    PERFORM pg_temp.must_refuse('an offer that is over', $q$SELECT pg_temp.take_out(2, 12, '{"since": "2026-12-30T10:30:00Z"}')$q$, 'WA011 sending back e0450000-0000-0000-0003-000000000012: the offer was over');
    PERFORM pg_temp.must_refuse('money on its way without a movement', $q$SELECT pg_temp.step(12, 'RETURNING')$q$, 'ck_send_back_movement');
    PERFORM pg_temp.must_refuse('a movement nobody made', $q$SELECT pg_temp.step(12, 'RETURNING', '{"movement_id": "e0450000-0000-0000-0004-000000000099"}')$q$, 'send_back_movement_id_fkey');
    PERFORM pg_temp.must_refuse('the movement of another', $q$SELECT pg_temp.step(12, 'RETURNING', '{"movement_id": "e0450000-0000-0000-0004-000000000013"}')$q$, 'send_back_movement_id_key');
    PERFORM pg_temp.must_refuse('another movement in the end', $q$SELECT pg_temp.step(13, 'RETURNED', '{"movement_id": "e0450000-0000-0000-0002-000000000013"}')$q$, 'WA011 sending back e0450000-0000-0000-0003-000000000013: its movement stays');
    PERFORM pg_temp.must_refuse('no movement in the end', $q$SELECT pg_temp.step(13, 'RETURNED', '{"movement_id": null}')$q$, 'ck_send_back_movement');
    RAISE NOTICE 'ok: what was offered stays as it was, is agreed to in time, and no step is saved over another';

    PERFORM pg_temp.must_refuse('one forgotten that is ' || status, format('DELETE FROM wallet.send_back WHERE send_back_id = %L', send_back_id),
            format('WA011 sending back %s is kept, because somebody agreed to it', send_back_id))
       FROM wallet.send_back WHERE status <> 'OFFERED';
    PERFORM pg_temp.must_refuse('all of them emptied', 'TRUNCATE wallet.send_back', 'LG003 wallet.send_back is');
    RAISE NOTICE 'ok: what somebody agreed to is kept';
END $$;

-- No card gets more than it paid ----------------------------------------------------------------

DO $$
BEGIN
    -- Top-up 1 put in 5,000 rupees for 61.01 dollars. 3,000 of them go back for 40 dollars, when the rupee has risen: half of it has arrived, and
    -- half is on its way. Of the dollars 21.01 are left, and of the rupees 2,000, also when the rupee has fallen.
    PERFORM pg_temp.offer(1, 1, 20, '{"amount": 1500, "market_rate": 75, "rate": 75, "returned": 20}');
    PERFORM pg_temp.take_out(1, 20);
    PERFORM pg_temp.give_back(20, '{"liabilities:wallet_card_money USD": 20, "assets:wallet_funds:sandbox-wallet-issuer USD": -20}');
    PERFORM pg_temp.offer(1, 1, 21, '{"amount": 1500, "market_rate": 75, "rate": 75, "returned": 20}');
    PERFORM pg_temp.take_out(1, 21);
    PERFORM pg_temp.offer(1, 1, 22, '{"amount": 2001, "market_rate": 100.05, "rate": 100.05, "returned": 20}');
    PERFORM pg_temp.must_refuse('a rupee more than was put in', 'SELECT pg_temp.take_out(1, 22)', 'WA011 sending back e0450000-0000-0000-0003-000000000022: with what went back before, that is more than the card paid');
    DELETE FROM wallet.send_back WHERE status = 'OFFERED' AND wallet_id = pg_temp.wallet_id(1);
    PERFORM pg_temp.offer(1, 1, 22, '{"amount": 1576.5, "market_rate": 75, "rate": 75, "returned": 21.02}');
    PERFORM pg_temp.must_refuse('a cent more than was paid', 'SELECT pg_temp.take_out(1, 22)', 'WA011 sending back e0450000-0000-0000-0003-000000000022: with what went back before, that is more than the card paid');
    DELETE FROM wallet.send_back WHERE status = 'OFFERED' AND wallet_id = pg_temp.wallet_id(1);
    PERFORM pg_temp.offer(1, 1, 22, '{"amount": 1575.75, "market_rate": 75, "rate": 75, "returned": 21.01}');
    PERFORM pg_temp.take_out(1, 22);
    PERFORM pg_temp.commit_now();
    -- All the dollars are back, and 424.25 rupees that no other card put in. The wallet has the money of the other two cards, too.
    PERFORM pg_temp.offer(1, 1, 23, '{"amount": 0.86, "returned": 0.01}');
    PERFORM pg_temp.must_refuse('a cent more, later', 'SELECT pg_temp.take_out(1, 23)', 'that is more than the card paid');
    PERFORM pg_temp.offer(1, 2, 24, '{"card_asset_key": "JPY", "market_rate": 0.5594, "rate": 0.5650, "returned": 8849}');
    PERFORM pg_temp.take_out(1, 24, p_lines => '{}');
    PERFORM pg_temp.commit_now();
    RAISE NOTICE 'ok: no card gets more than it paid, and nobody more than was put in with it, however often money goes back';
END $$;

-- Whose money goes back -------------------------------------------------------------------------

DO $$
DECLARE
    -- What became of somebody's papers, and what the rule says about their money.
    one RECORD;
    n INTEGER := 60;
    step TEXT;
    sent CONSTANT TEXT := $q$SELECT pg_temp.move(%s, gen_random_uuid(), 'SENT_BACK', -1, %L)$q$;
    said BOOLEAN[] := '{}';
BEGIN
    FOR one IN SELECT * FROM (VALUES
        ('nobody has seen any papers', NULL, FALSE),
        ('their first papers wait', 'SENT', FALSE),
        ('their first papers were rejected', 'SENT REJECTED', FALSE),
        ('their papers are approved', 'SENT APPROVED', TRUE),
        ('their approval was taken back', 'SENT APPROVED REVOKED', FALSE),
        ('their approval was taken back, and others wait', 'SENT APPROVED REVOKED SENT', FALSE),
        ('their approval was taken back, and others were rejected', 'SENT APPROVED REVOKED SENT REJECTED', FALSE),
        ('their approval was taken back, and others were approved', 'SENT APPROVED REVOKED SENT APPROVED', TRUE),
        ('their visa has ended, others were approved, and that was taken back', 'SENT APPROVED REPLACED SENT APPROVED REVOKED', FALSE),
        ('their visa has ended, and others wait', 'SENT APPROVED REPLACED SENT', TRUE),
        ('their visa has ended, and others were rejected', 'SENT APPROVED REPLACED SENT REJECTED', TRUE),
        ('their visa has ended, and others say they hold a public office', 'SENT APPROVED REPLACED OFFICE', TRUE),
        ('their visa has ended, and the passport was reported lost', 'SENT APPROVED REPLACED LOST', FALSE),
        ('their visa has ended, and they are on a sanctions list', 'SENT APPROVED REPLACED LISTED', FALSE),
        ('others that say so were rejected', 'SENT APPROVED REPLACED LISTED REJECTED', FALSE),
        ('others that do not say so came after that', 'SENT APPROVED REPLACED LISTED REJECTED SENT', TRUE)) AS history (what, steps, may_go_back)
    LOOP
        n := n + 1;
        PERFORM pg_temp.open_wallet(n);
        FOREACH step IN ARRAY coalesce(string_to_array(one.steps, ' '), '{}') LOOP
            CASE step
                WHEN 'SENT' THEN PERFORM pg_temp.send_papers(n, (SELECT 1000 + count(*)::INTEGER FROM wallet.person_check));
                WHEN 'OFFICE' THEN PERFORM pg_temp.send_papers(n, (SELECT 1000 + count(*)::INTEGER FROM wallet.person_check), '{HOLDS_PUBLIC_OFFICE}');
                WHEN 'LOST' THEN PERFORM pg_temp.send_papers(n, (SELECT 1000 + count(*)::INTEGER FROM wallet.person_check), '{HOLDS_PUBLIC_OFFICE,PASSPORT_REPORTED_LOST}');
                WHEN 'LISTED' THEN PERFORM pg_temp.send_papers(n, (SELECT 1000 + count(*)::INTEGER FROM wallet.person_check), '{ON_SANCTIONS_LIST}');
                ELSE PERFORM pg_temp.decide((SELECT right(check_id::TEXT, 12)::INTEGER FROM wallet.person_check WHERE wallet_id = pg_temp.wallet_id(n) ORDER BY check_number DESC LIMIT 1), step);
            END CASE;
        END LOOP;
        IF wallet.money_may_go_back(pg_temp.wallet_id(n)) IS DISTINCT FROM one.may_go_back THEN
            RAISE EXCEPTION 'FAILED: % (money may go back: %)', one.what, wallet.money_may_go_back(pg_temp.wallet_id(n));
        END IF;
        said := said || one.may_go_back;

        -- The movement itself is refused by that rule, or then only because there is nothing in the wallet: long after the visa, too.
        PERFORM pg_temp.must_refuse(one.what, format(sent, n, '2027-06-01T10:00:00Z'),
            CASE WHEN one.may_go_back THEN 'movement_balance_after_check' ELSE format('WA007 wallet %s: the papers of its owner let no money go back', pg_temp.wallet_id(n)) END);
        PERFORM pg_temp.must_refuse(one.what, replace(replace(format(sent, n, '2027-06-01T10:00:00Z'), 'SENT_BACK', 'PAYMENT'), '-1', '-1'),
            format('WA007 wallet %s: the papers of its owner let no money move', pg_temp.wallet_id(n)));
    END LOOP;
    PERFORM pg_temp.commit_now();
    IF (SELECT array_agg(wallet.money_may_go_back(pg_temp.wallet_id(60 + nth)) ORDER BY nth) FROM generate_series(1, n - 60) AS nth) <> said THEN
        RAISE EXCEPTION 'FAILED: the papers of others decide whether money may go back';
    END IF;
    RAISE NOTICE 'ok: money goes back to somebody whose papers staff approved, also after the visa, but not while that is taken back or nobody may deal with them';

    UPDATE wallet.holder SET frozen_by_holder_at = '2026-12-30T10:20:00Z', sign_outs = 1, row_version = 2 WHERE wallet_id = pg_temp.wallet_id(2);
    PERFORM pg_temp.must_refuse('money out of a wallet its owner froze', 'SELECT pg_temp.take_out(2, 12)', 'WA007 wallet e0450000-0000-0000-0000-000000000002 is frozen');
    UPDATE wallet.holder SET frozen_by_holder_at = NULL, frozen_by_staff_at = '2026-12-30T10:20:00Z', sign_outs = 2, row_version = 3 WHERE wallet_id = pg_temp.wallet_id(2);
    PERFORM pg_temp.must_refuse('money out of a wallet that staff froze', 'SELECT pg_temp.take_out(2, 12)', 'WA007 wallet e0450000-0000-0000-0000-000000000002 is frozen');
    UPDATE wallet.holder SET frozen_by_staff_at = NULL, row_version = 4 WHERE wallet_id = pg_temp.wallet_id(2);
    INSERT INTO wallet.wallet (wallet_id, opened_at) VALUES (pg_temp.wallet_id(99), '2026-12-30T10:00:00Z');
    INSERT INTO wallet.balance (wallet_id, asset_key, issuer, amount, movement_count, row_version) VALUES (pg_temp.wallet_id(99), 'INR', 'sandbox-wallet-issuer', 0, 0, 1);
    PERFORM pg_temp.must_refuse('money out of a wallet that is nobody''s', format(sent, 99, '2026-12-30T10:25:00Z'), 'WA007 wallet e0450000-0000-0000-0000-000000000099 is nobody');
    INSERT INTO wallet.holder (wallet_id, address, password_hash, signed_up_at)
    VALUES (pg_temp.wallet_id(99), 'visitor-99@example.com', 'pbkdf2-sha256:600000:' || repeat('s', 22) || ':' || repeat('h', 43), '2026-12-30T10:00:00Z');
    PERFORM pg_temp.commit_now();
    RAISE NOTICE 'ok: nothing goes back out of a frozen wallet, or one that is nobody''s';
END $$;

-- The books say what happened -------------------------------------------------------------------

DO $$
DECLARE
    one RECORD;
BEGIN
    PERFORM pg_temp.must_refuse('money that goes back into the wallet', $q$SELECT pg_temp.move(2, gen_random_uuid(), 'SENT_BACK', 1)$q$, 'ck_movement_kind');
    PERFORM pg_temp.must_refuse('a movement that moves nothing', $q$SELECT pg_temp.move(2, gen_random_uuid(), 'SENT_BACK', 0)$q$, 'ck_movement_kind');
    PERFORM pg_temp.must_refuse('a movement of no known kind', $q$SELECT pg_temp.move(2, gen_random_uuid(), 'LOST', -1)$q$, 'ck_movement_kind');
    PERFORM pg_temp.commit_must_refuse('money that left for no card',
        $q$SELECT pg_temp.move(2, pg_temp.sent_id(98), 'SENT_BACK', -1), pg_temp.book(pg_temp.sent_id(98), '{"liabilities:wallet_balances INR": 1, "assets:wallet_funds:sandbox-wallet-issuer INR": -1}')$q$,
        'WA011 movement e0450000-0000-0000-0004-000000000098 sent money back to no card');
    PERFORM pg_temp.commit_must_refuse('a payment to a shop that goes to a card', $q$SELECT pg_temp.take_out(2, 12, p_kind => 'PAYMENT')$q$,
        'WA011 sending back e0450000-0000-0000-0003-000000000012: its movement did not take');
    PERFORM pg_temp.commit_must_refuse('less out of the wallet than was agreed', 'SELECT pg_temp.take_out(2, 12, p_less => 1)', 'WA011 sending back e0450000-0000-0000-0003-000000000012: its movement did not take');
    PERFORM pg_temp.add(5, 15, 5000, 'USD', 61.01, 81.9605);
    PERFORM pg_temp.commit_must_refuse('money out of somebody else''s wallet', 'SELECT pg_temp.take_out(5, 12)', 'WA011 sending back e0450000-0000-0000-0003-000000000012: its movement did not take');
    RAISE NOTICE 'ok: what goes back to a card left this wallet for it, and nothing leaves a wallet for no card';

    -- Wallet 5 has a second card, and both were offered together.
    PERFORM pg_temp.add(5, 16, 5000, 'USD', 61.01, 81.9605);
    PERFORM pg_temp.offer(5, 15, 15, jsonb_build_object('offer_id', pg_temp.id(6, 99)));
    PERFORM pg_temp.offer(5, 16, 16, jsonb_build_object('offer_id', pg_temp.id(6, 99)));
    PERFORM pg_temp.commit_now();
    PERFORM pg_temp.commit_must_refuse('a part of what was offered', 'SELECT pg_temp.take_out(5, 15)', 'WA011 sending back e0450000-0000-0000-0003-000000000015: only a part');
    PERFORM pg_temp.commit_must_refuse('one of two that goes to a shop', $q$SELECT pg_temp.take_out(5, 15), pg_temp.take_out(5, 16, p_kind => 'PAYMENT')$q$,
        'WA011 sending back e0450000-0000-0000-0003-000000000016: its movement did not take');
    PERFORM pg_temp.take_out(5, 15);
    PERFORM pg_temp.take_out(5, 16);
    PERFORM pg_temp.commit_now();
    RAISE NOTICE 'ok: all that was offered together leaves the wallet, or nothing';

    FOR one IN SELECT * FROM (VALUES
        ('money that is owed to nobody', '{"liabilities:wallet_card_money USD": 0, "assets:wallet_funds:sandbox-wallet-issuer USD": 0}'),
        ('less owed than was shown', '{"liabilities:wallet_card_money USD": -58, "assets:wallet_funds:sandbox-wallet-issuer USD": 58}'),
        ('money the person owes', '{"liabilities:wallet_card_money USD": 58.41, "assets:wallet_funds:sandbox-wallet-issuer USD": -58.41}'),
        ('money owed in another currency', '{"liabilities:wallet_card_money USD": 0, "assets:wallet_funds:sandbox-wallet-issuer USD": 0,
            "liabilities:wallet_card_money GBP": -58.41, "assets:wallet_funds:sandbox-wallet-issuer GBP": 58.41}'),
        ('a fee that nobody was shown', '{"revenue:wallet_fees INR": -100, "assets:receivable_from_wallet_issuer:sandbox-wallet-issuer INR": 100}'),
        ('a tax on no fee', '{"liabilities:wallet_gst_payable INR": -18, "assets:receivable_from_wallet_issuer:sandbox-wallet-issuer INR": 18}')) AS wrong (what, lines)
    LOOP
        PERFORM pg_temp.commit_must_refuse(one.what, format('SELECT pg_temp.take_out(2, 12, p_lines => %L)', one.lines),
            'WA011 sending back e0450000-0000-0000-0003-000000000012 is RETURNING, but the books say');
    END LOOP;
    PERFORM pg_temp.commit_must_refuse('money owed for an offer nobody agreed to',
        $q$SELECT pg_temp.book(pg_temp.back_id(12), '{"liabilities:wallet_card_money USD": -58.41, "assets:wallet_funds:sandbox-wallet-issuer USD": 58.41}')$q$,
        'WA011 sending back e0450000-0000-0000-0003-000000000012 is OFFERED, but the books say');
    PERFORM pg_temp.commit_must_refuse('money that arrived and is still owed', $q$SELECT pg_temp.give_back(13, '{}')$q$, 'WA011 sending back e0450000-0000-0000-0003-000000000013 is RETURNED, but the books say');
    PERFORM pg_temp.commit_must_refuse('money that did not arrive and is not owed any more',
        $q$SELECT pg_temp.book(pg_temp.back_id(13), '{"liabilities:wallet_card_money USD": 58.41, "assets:wallet_funds:sandbox-wallet-issuer USD": -58.41}')$q$,
        'WA011 sending back e0450000-0000-0000-0003-000000000013 is RETURNING, but the books say');
    PERFORM pg_temp.commit_must_refuse('money that arrived twice',
        $q$SELECT pg_temp.book(pg_temp.back_id(14), '{"liabilities:wallet_card_money USD": 58.41, "assets:wallet_funds:sandbox-wallet-issuer USD": -58.41}')$q$,
        'WA011 sending back e0450000-0000-0000-0003-000000000014 is RETURNED, but the books say');
    PERFORM pg_temp.commit_must_refuse('an entry of nobody''s for a card',
        $q$SELECT pg_temp.book(NULL, '{"liabilities:wallet_card_money USD": -1, "assets:wallet_funds:sandbox-wallet-issuer USD": 1}')$q$, 'WA010 only money that is added with a card');
    PERFORM pg_temp.commit_must_refuse('an entry that belongs to nothing',
        $q$SELECT pg_temp.book(pg_temp.back_id(97), '{"liabilities:gst_payable INR": -1, "assets:wallet_funds:sandbox-wallet-issuer INR": 1}')$q$, 'LG004 journal entry');
    INSERT INTO wallet.balance (wallet_id, asset_key, issuer, amount, movement_count, row_version) VALUES (pg_temp.wallet_id(3), 'GBP', 'sandbox-wallet-issuer', 0, 0, 1);
    ALTER TABLE wallet.movement DISABLE TRIGGER movement_append_only;
    PERFORM pg_temp.commit_must_refuse('a movement that says it was another currency',
        $q$WITH other AS (UPDATE wallet.movement SET asset_key = 'GBP' WHERE movement_id = pg_temp.sent_id(13) RETURNING 1) SELECT pg_temp.give_back(13) FROM other$q$,
        'WA011 sending back e0450000-0000-0000-0003-000000000013: its movement did not take');
    ALTER TABLE wallet.movement ENABLE TRIGGER movement_append_only;
    PERFORM pg_temp.give_back(13);
    PERFORM pg_temp.commit_now();
    RAISE NOTICE 'ok: what goes back is owed to its owner until the card has it, exactly, and costs no fee';
END $$;

ROLLBACK;
