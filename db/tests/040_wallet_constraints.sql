-- Constraint tests for 040_wallets. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/040_wallet_constraints.sql

BEGIN;

-- What is checked here came before 046, when money could be added without a card. It is looked at by itself, without the steps of a card's
-- payment.
ALTER TABLE wallet.movement DISABLE TRIGGER movement_is_paid_by_a_card;

INSERT INTO gateway.asset (asset_key, kind, code, network, scale, network_fee_asset_key, name) VALUES
    ('INR', 'FIAT', 'INR', NULL, 2, NULL, 'Indian Rupee'),
    ('SGD', 'FIAT', 'SGD', NULL, 2, NULL, 'Singapore Dollar')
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

-- The ID of the wallet n, and of movement m of wallet n.
CREATE FUNCTION pg_temp.id(n INTEGER) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$ SELECT ('e0400000-0000-0000-0000-' || lpad(n::TEXT, 12, '0'))::UUID $$;
CREATE FUNCTION pg_temp.movement_id(n INTEGER, m INTEGER) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$
    SELECT ('e0400000-0000-0000-' || lpad(n::TEXT, 4, '0') || '-' || lpad(m::TEXT, 12, '0'))::UUID $$;

-- The wallet of somebody who signed up for it, and whose passport and visa were approved: without them no money moves in it, which came with
-- 041 to 043.
CREATE FUNCTION pg_temp.open_wallet(n INTEGER) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.wallet (wallet_id, opened_at) VALUES (pg_temp.id(n), '2026-12-28T10:00:00Z');
    INSERT INTO wallet.holder (wallet_id, address, password_hash, signed_up_at)
    VALUES (pg_temp.id(n), 'visitor-' || n || '@example.com', 'pbkdf2-sha256:600000:' || repeat('s', 22) || ':' || repeat('h', 43), '2026-12-28T10:00:00Z');
    INSERT INTO wallet.person_check (
        check_id, wallet_id, status, passport, visa, provider, reference, person_reference, person_name, nationality, visa_until, findings, sent_at, since)
    VALUES (pg_temp.id(n), pg_temp.id(n), 'UNDER_REVIEW', 'XXXX0001', 'XXXX0030', 'a-company', 'check-' || n, 'person-' || n, 'Maya Testperson', 'UTO',
            '2027-01-27', '{}', '2026-12-28T10:00:00Z', '2026-12-28T10:00:00Z');
    UPDATE wallet.person_check SET status = 'APPROVED' WHERE check_id = pg_temp.id(n);
    INSERT INTO wallet.holder_action (wallet_id, sequence, action, reviewer, reason, check_id, occurred_at)
    VALUES (pg_temp.id(n), 1, 'PAPERS_APPROVED', 'asha', 'Saw both papers', pg_temp.id(n), '2026-12-28T10:00:00Z');
$$;

CREATE FUNCTION pg_temp.open_balance(
    n INTEGER,
    p_asset TEXT DEFAULT 'INR',
    p_amount NUMERIC DEFAULT 0,
    p_count INTEGER DEFAULT 0,
    p_version INTEGER DEFAULT 1,
    p_issuer TEXT DEFAULT 'sandbox-wallet-issuer') RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.balance (wallet_id, asset_key, issuer, amount, movement_count, row_version)
    VALUES (pg_temp.id(n), p_asset, p_issuer, p_amount, p_count, p_version);
$$;

-- What the gateway saves together: the balance that a movement leaves, the movement, and its entry in the books.
CREATE FUNCTION pg_temp.set_balance(n INTEGER, p_amount NUMERIC, p_count INTEGER, p_asset TEXT DEFAULT 'INR') RETURNS VOID LANGUAGE sql AS $$
    UPDATE wallet.balance SET amount = p_amount, movement_count = p_count, row_version = row_version + 1
     WHERE wallet_id = pg_temp.id(n) AND asset_key = p_asset;
$$;

CREATE FUNCTION pg_temp.move(
    n INTEGER,
    m INTEGER,
    p_kind TEXT,
    p_change NUMERIC,
    p_after NUMERIC,
    p_asset TEXT DEFAULT 'INR',
    p_request TEXT DEFAULT NULL,
    p_description TEXT DEFAULT 'Test money',
    p_id UUID DEFAULT NULL) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.movement (movement_id, wallet_id, asset_key, number, kind, change, balance_after, description, request_id, occurred_at)
    VALUES (coalesce(p_id, pg_temp.movement_id(n, m)), pg_temp.id(n), p_asset, m, p_kind, p_change, p_after, p_description,
            coalesce(p_request, 'request-' || m), '2026-12-28T10:00:00Z');
$$;

-- An entry with two lines: one on what is owed to people, on the given side, and the other on the money itself.
CREATE FUNCTION pg_temp.book(
    subject UUID,
    p_side TEXT,
    p_amount NUMERIC,
    p_asset TEXT DEFAULT 'INR',
    p_account TEXT DEFAULT 'liabilities:wallet_balances') RETURNS VOID LANGUAGE sql AS $$
    WITH entry AS (
        INSERT INTO ledger.journal_entry (entry_id, kind, order_id, posted_at)
        VALUES (gen_random_uuid(), 'WALLET_TEST', subject, '2026-12-28T10:00:00Z')
        RETURNING entry_id
    )
    INSERT INTO ledger.journal_line (entry_id, line_number, account_code, asset_key, side, amount)
    SELECT entry_id, 1, p_account, p_asset, p_side, p_amount FROM entry
    UNION ALL
    SELECT entry_id, 2, 'assets:wallet_funds:sandbox-wallet-issuer', p_asset, CASE p_side WHEN 'CREDIT' THEN 'DEBIT' ELSE 'CREDIT' END, p_amount FROM entry;
$$;

-- All three, as they belong together: movement m of wallet n puts money in, or takes it out.
CREATE FUNCTION pg_temp.make(n INTEGER, m INTEGER, p_kind TEXT, p_change NUMERIC, p_after NUMERIC, p_asset TEXT DEFAULT 'INR') RETURNS VOID LANGUAGE sql AS $$
    SELECT pg_temp.set_balance(n, p_after, m, p_asset);
    SELECT pg_temp.move(n, m, p_kind, p_change, p_after, p_asset, p_request => p_asset || '-' || m,
        p_id => CASE p_asset WHEN 'INR' THEN pg_temp.movement_id(n, m) ELSE pg_temp.movement_id(n, 1000 + m) END);
    SELECT pg_temp.book(CASE p_asset WHEN 'INR' THEN pg_temp.movement_id(n, m) ELSE pg_temp.movement_id(n, 1000 + m) END,
        CASE WHEN p_change < 0 THEN 'DEBIT' ELSE 'CREDIT' END, abs(p_change), p_asset);
$$;

-- Opening a wallet ------------------------------------------------------------------------------

DO $$
DECLARE
    refused_name TEXT;
BEGIN
    PERFORM pg_temp.open_wallet(1);
    PERFORM pg_temp.open_wallet(2);
    PERFORM pg_temp.must_refuse('a wallet opened twice', 'SELECT pg_temp.open_wallet(2)', 'wallet_pkey');
    RAISE NOTICE 'ok: a wallet has an ID of its own';

    PERFORM pg_temp.must_refuse('a balance that starts with money', 'SELECT pg_temp.open_balance(1, p_amount => 1)', 'WA001 the balance of wallet');
    PERFORM pg_temp.must_refuse('a balance that starts with movements', 'SELECT pg_temp.open_balance(1, p_count => 1)', 'WA001 the balance of wallet');
    PERFORM pg_temp.must_refuse('a balance that starts at a later version', 'SELECT pg_temp.open_balance(1, p_version => 2)', 'WA001 the balance of wallet');
    PERFORM pg_temp.must_refuse('a balance of no wallet', 'SELECT pg_temp.open_balance(9)', 'balance_wallet_id_fkey');
    PERFORM pg_temp.must_refuse('a balance in a currency nobody knows', $q$SELECT pg_temp.open_balance(1, 'XXX')$q$, 'balance_asset_key_fkey');
    FOREACH refused_name IN ARRAY ARRAY['', 'Issuer', 'an issuer', '-issuer', repeat('x', 64)] LOOP
        PERFORM pg_temp.must_refuse('a balance held by [' || refused_name || ']', format('SELECT pg_temp.open_balance(1, p_issuer => %L)', refused_name), 'balance_issuer_check');
    END LOOP;
    PERFORM pg_temp.open_balance(1);
    PERFORM pg_temp.open_balance(1, 'SGD', p_issuer => repeat('x', 63));
    PERFORM pg_temp.open_balance(2);
    PERFORM pg_temp.must_refuse('a second balance in rupees', 'SELECT pg_temp.open_balance(1)', 'balance_pkey');
    RAISE NOTICE 'ok: a balance starts empty, one for each currency, and says which licensed company holds the money';
END $$;

-- Money comes and goes --------------------------------------------------------------------------

DO $$
BEGIN
    -- The balance, the movement and the books are saved one after another, in whichever order: they are compared at the commit. (Before the
    -- first commit_now, so that it is the rules themselves that wait for it.)
    PERFORM pg_temp.make(1, 1, 'MONEY_ADDED', 15000, 15000);
    PERFORM pg_temp.open_wallet(3);
    PERFORM pg_temp.open_balance(3);
    PERFORM pg_temp.book(pg_temp.movement_id(3, 1), 'CREDIT', 7);
    PERFORM pg_temp.move(3, 1, 'MONEY_ADDED', 7, 7);
    PERFORM pg_temp.set_balance(3, 7, 1);
    PERFORM pg_temp.commit_now();
    PERFORM pg_temp.make(1, 2, 'PAYMENT', -480.50, 14519.50);
    PERFORM pg_temp.make(1, 3, 'PAYMENT', -14519.50, 0);
    PERFORM pg_temp.make(1, 4, 'MONEY_ADDED', 0.01, 0.01);
    PERFORM pg_temp.make(1, 1, 'MONEY_ADDED', 20, 20, 'SGD');
    PERFORM pg_temp.commit_now();
    IF (SELECT (amount, movement_count, row_version) FROM wallet.balance WHERE wallet_id = pg_temp.id(1) AND asset_key = 'INR') <> (0.01, 4, 5) THEN
        RAISE EXCEPTION 'FAILED: the balance is not what the movements left';
    END IF;
    RAISE NOTICE 'ok: money is added and spent, down to nothing, and each currency is counted by itself';
END $$;

DO $$
DECLARE
    made TEXT := 'SELECT pg_temp.move(%s, %s, %L, %s, %s)';
    part TEXT;
BEGIN
    PERFORM pg_temp.must_refuse('nothing added', format(made, 1, 5, 'MONEY_ADDED', 0, 0.01), 'ck_movement_kind');
    PERFORM pg_temp.must_refuse('nothing paid', format(made, 1, 5, 'PAYMENT', 0, 0.01), 'ck_movement_kind');
    PERFORM pg_temp.must_refuse('money added that takes some out', format(made, 1, 5, 'MONEY_ADDED', -0.01, 0), 'ck_movement_kind');
    PERFORM pg_temp.must_refuse('a payment that puts money in', format(made, 1, 5, 'PAYMENT', 0.01, 0.02), 'ck_movement_kind');
    PERFORM pg_temp.must_refuse('a kind of movement nobody knows', format(made, 1, 5, 'GIFT', 1, 1.01), 'ck_movement_kind');
    PERFORM pg_temp.must_refuse('more spent than there is', format(made, 1, 5, 'PAYMENT', -0.02, -0.01), 'movement_balance_after_check');
    PERFORM pg_temp.must_refuse('money added that leaves less', format(made, 1, 5, 'MONEY_ADDED', 0.01, 0), 'WA002 movement 5 of wallet');
    PERFORM pg_temp.must_refuse('a payment that leaves more', format(made, 1, 5, 'PAYMENT', -0.01, 0.02), 'WA002 movement 5 of wallet');
    PERFORM pg_temp.must_refuse('a movement that leaves too much', format(made, 1, 5, 'MONEY_ADDED', 1, 1.02), 'WA002 movement 5 of wallet');
    PERFORM pg_temp.must_refuse('a number left out', format(made, 1, 6, 'MONEY_ADDED', 1, 1.01), 'WA002 movement 6 of wallet');
    PERFORM pg_temp.must_refuse('a number used again', format(made, 1, 4, 'MONEY_ADDED', 1, 1.01), 'WA002 movement 4 of wallet');
    PERFORM pg_temp.must_refuse('a first movement that is not number 1', format(made, 2, 2, 'MONEY_ADDED', 1, 1), 'WA002 movement 2 of wallet');
    PERFORM pg_temp.must_refuse('a first movement on top of nothing', format(made, 2, 1, 'MONEY_ADDED', 1, 2), 'WA002 movement 1 of wallet');
    PERFORM pg_temp.must_refuse('more decimal places than rupees have', format(made, 1, 5, 'MONEY_ADDED', 0.005, 0.015), 'WA002 movement');
    PERFORM pg_temp.must_refuse('a movement of a balance that is not there', $q$SELECT pg_temp.move(2, 1, 'MONEY_ADDED', 1, 1, 'SGD')$q$, 'fk_movement_balance');
    RAISE NOTICE 'ok: a movement continues from the one before it, in whole paise, and never leaves less than nothing';

    PERFORM pg_temp.must_refuse('the same request again', $q$SELECT pg_temp.move(1, 5, 'MONEY_ADDED', 1, 1.01, p_request => 'INR-1')$q$, 'ux_movement_request');
    PERFORM pg_temp.must_refuse('the same request again in another currency', $q$SELECT pg_temp.move(1, 5, 'MONEY_ADDED', 1, 1.01, p_request => 'SGD-1')$q$, 'ux_movement_request');
    PERFORM pg_temp.must_refuse('a request without an ID', $q$SELECT pg_temp.move(1, 5, 'MONEY_ADDED', 1, 1.01, p_request => '')$q$, 'movement_request_id_check');
    PERFORM pg_temp.must_refuse('a request with a long ID', $q$SELECT pg_temp.move(1, 5, 'MONEY_ADDED', 1, 1.01, p_request => repeat('x', 256))$q$, 'movement_request_id_check');
    FOREACH part IN ARRAY ARRAY['', ' ', ' Shop', 'Shop ', E'A\nshop', repeat('x', 101)] LOOP
        PERFORM pg_temp.must_refuse('a movement called [' || part || ']', format($q$SELECT pg_temp.move(1, 5, 'MONEY_ADDED', 1, 1.01, p_description => %L)$q$, part), 'movement_description_check');
    END LOOP;
    PERFORM pg_temp.must_refuse('a movement with the ID of another', $q$SELECT pg_temp.move(1, 5, 'MONEY_ADDED', 1, 1.01, p_id => pg_temp.movement_id(1, 1))$q$, 'movement_pkey');
    RAISE NOTICE 'ok: a request makes one movement, which says where the money came from or went';
END $$;

-- A balance is what its movements add up to -----------------------------------------------------

DO $$
BEGIN
    PERFORM pg_temp.must_refuse('a balance below nothing', 'SELECT pg_temp.set_balance(1, -0.01, 4)', 'balance_amount_check');
    PERFORM pg_temp.must_refuse('a balance moved to another wallet', $q$UPDATE wallet.balance SET wallet_id = pg_temp.id(2), row_version = row_version + 1 WHERE asset_key = 'SGD'$q$, 'WA001 whose a balance is');
    PERFORM pg_temp.must_refuse('a balance turned into another currency', $q$UPDATE wallet.balance SET asset_key = 'SGD', row_version = row_version + 1 WHERE wallet_id = pg_temp.id(2)$q$, 'WA001 whose a balance is');
    PERFORM pg_temp.must_refuse('the money given to another company', $q$UPDATE wallet.balance SET issuer = 'another-issuer', row_version = row_version + 1 WHERE wallet_id = pg_temp.id(2)$q$, 'WA001 whose a balance is');
    PERFORM pg_temp.must_refuse('a change that keeps the version', $q$UPDATE wallet.balance SET amount = 1 WHERE wallet_id = pg_temp.id(2)$q$, 'WA001 the balance of wallet');
    PERFORM pg_temp.must_refuse('a change that skips a version', $q$UPDATE wallet.balance SET row_version = row_version + 2 WHERE wallet_id = pg_temp.id(2)$q$, 'WA001 the balance of wallet');
    RAISE NOTICE 'ok: whose a balance is, its currency and who holds the money never change, and each change raises its version by one';

    PERFORM pg_temp.commit_must_refuse('money out of nowhere', 'SELECT pg_temp.set_balance(2, 100, 0)', 'WA003 wallet');
    PERFORM pg_temp.commit_must_refuse('a movement only counted', 'SELECT pg_temp.set_balance(2, 0, 1)', 'WA003 wallet');
    PERFORM pg_temp.commit_must_refuse('money taken without a movement', 'SELECT pg_temp.set_balance(1, 0, 4)', 'WA003 wallet');
    PERFORM pg_temp.commit_must_refuse('a movement that the balance does not show',
        $q$SELECT pg_temp.move(2, 1, 'MONEY_ADDED', 5, 5), pg_temp.book(pg_temp.movement_id(2, 1), 'CREDIT', 5)$q$, 'WA003 wallet');
    PERFORM pg_temp.commit_must_refuse('a balance that shows something else',
        $q$SELECT pg_temp.move(2, 1, 'MONEY_ADDED', 5, 5), pg_temp.book(pg_temp.movement_id(2, 1), 'CREDIT', 5), pg_temp.set_balance(2, 6, 1)$q$, 'WA003 wallet');
    RAISE NOTICE 'ok: a balance never changes without a movement, nor a movement without the balance';
END $$;

-- Every movement is in the books ----------------------------------------------------------------

DO $$
DECLARE
    -- Movement 1 of wallet 2 adds 5 rupees, with an entry in the books that must be refused.
    adds TEXT := $q$SELECT pg_temp.set_balance(2, 5, 1), pg_temp.move(2, 1, 'MONEY_ADDED', 5, 5)$q$;
    booked TEXT := ', pg_temp.book(pg_temp.movement_id(2, 1), %L, %s, %L)';
BEGIN
    PERFORM pg_temp.commit_must_refuse('a movement that is not in the books', adds, 'WA004 movement');
    PERFORM pg_temp.commit_must_refuse('a movement booked for less', adds || format(booked, 'CREDIT', 4.99, 'INR'), 'WA004 movement');
    PERFORM pg_temp.commit_must_refuse('a movement booked the wrong way round', adds || format(booked, 'DEBIT', 5, 'INR'), 'WA004 movement');
    PERFORM pg_temp.commit_must_refuse('a movement booked in another currency', adds || format(booked, 'CREDIT', 5, 'SGD'), 'WA004 movement');
    PERFORM pg_temp.commit_must_refuse('a movement booked in another currency too', adds || format(booked, 'CREDIT', 5, 'INR') || format(booked, 'CREDIT', 5, 'SGD'), 'WA004 movement');
    PERFORM pg_temp.commit_must_refuse('a movement booked twice', adds || format(booked, 'CREDIT', 5, 'INR') || format(booked, 'CREDIT', 5, 'INR'), 'WA004 movement');
    PERFORM pg_temp.commit_must_refuse('a movement booked on another account',
        adds || $q$, pg_temp.book(pg_temp.movement_id(2, 1), 'CREDIT', 5, 'INR', 'liabilities:funds_held_for_customers')$q$, 'WA004 movement');
    PERFORM pg_temp.commit_must_refuse('a movement booked once more, later', $q$SELECT pg_temp.book(pg_temp.movement_id(1, 1), 'CREDIT', 1)$q$, 'WA004 movement');
    PERFORM pg_temp.commit_must_refuse('what is owed to people changed by an entry of nobody''s', $q$SELECT pg_temp.book(NULL, 'CREDIT', 1)$q$, 'WA004 only a movement of a wallet');
    RAISE NOTICE 'ok: what the books say a movement moved is what it moved, and nothing else touches what is owed to people';

    PERFORM pg_temp.commit_must_refuse('an entry that belongs to nothing',
        $q$SELECT pg_temp.book(pg_temp.movement_id(9, 9), 'CREDIT', 1, 'INR', 'liabilities:funds_held_for_customers')$q$, 'LG004 journal entry');
    PERFORM pg_temp.book(pg_temp.movement_id(1, 1), 'CREDIT', 1, 'INR', 'liabilities:gst_payable');
    PERFORM pg_temp.book(NULL, 'CREDIT', 1, 'INR', 'liabilities:gst_payable');
    PERFORM pg_temp.commit_now();
    RAISE NOTICE 'ok: an entry may belong to a movement of a wallet, one that is not about wallets needs none, and one that belongs to something unknown is still refused';
END $$;

-- Nothing is lost -------------------------------------------------------------------------------

DO $$
BEGIN
    PERFORM pg_temp.must_refuse('a wallet opened another day', $q$UPDATE wallet.wallet SET opened_at = opened_at - INTERVAL '1 day'$q$, 'LG003 wallet.wallet is');
    PERFORM pg_temp.must_refuse('a wallet deleted', 'DELETE FROM wallet.wallet WHERE wallet_id = pg_temp.id(2)', 'LG003 wallet.wallet is');
    PERFORM pg_temp.must_refuse('a balance deleted', 'DELETE FROM wallet.balance WHERE wallet_id = pg_temp.id(2)', 'LG003 wallet.balance is');
    PERFORM pg_temp.must_refuse('a movement changed', $q$UPDATE wallet.movement SET description = 'Something else' WHERE wallet_id = pg_temp.id(1)$q$, 'LG003 wallet.movement is');
    PERFORM pg_temp.must_refuse('a movement deleted', 'DELETE FROM wallet.movement WHERE wallet_id = pg_temp.id(1)', 'LG003 wallet.movement is');
    RAISE NOTICE 'ok: wallets, balances and movements are kept, and neither a wallet nor a movement is changed';

    -- Each table by itself: with CASCADE, the refusal of another table would hide that this one has none.
    ALTER TABLE wallet.top_up DROP CONSTRAINT top_up_movement_id_fkey; -- which came with 044
    ALTER TABLE wallet.send_back DROP CONSTRAINT send_back_movement_id_fkey; -- and with 045
    PERFORM pg_temp.must_refuse('the movements truncated', 'TRUNCATE wallet.movement', 'LG003 wallet.movement is');
    ALTER TABLE wallet.movement DROP CONSTRAINT fk_movement_balance;
    ALTER TABLE wallet.top_up DROP CONSTRAINT fk_top_up_balance; -- with 044 too
    PERFORM pg_temp.must_refuse('the balances truncated', 'TRUNCATE wallet.balance', 'LG003 wallet.balance is');
    ALTER TABLE wallet.balance DROP CONSTRAINT balance_wallet_id_fkey;
    ALTER TABLE wallet.holder DROP CONSTRAINT holder_wallet_id_fkey; -- with 041
    ALTER TABLE wallet.holder_action DROP CONSTRAINT holder_action_wallet_id_fkey; -- with 042
    PERFORM pg_temp.must_refuse('the wallets truncated', 'TRUNCATE wallet.wallet', 'LG003 wallet.wallet is');
    RAISE NOTICE 'ok: no table of the wallets can be emptied';
END $$;

ROLLBACK;
