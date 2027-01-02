-- Constraint tests for 046_wallet_money_from_cards. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/046_wallet_money_from_cards_constraints.sql

BEGIN;

INSERT INTO gateway.asset (asset_key, kind, code, network, scale, network_fee_asset_key, name) VALUES
    ('INR', 'FIAT', 'INR', NULL, 2, NULL, 'Indian Rupee'),
    ('USD', 'FIAT', 'USD', NULL, 2, NULL, 'US Dollar')
ON CONFLICT (asset_key) DO NOTHING;

-- What a commit checks, now; what comes next is left for the next commit again.
CREATE FUNCTION pg_temp.commit_now() RETURNS VOID LANGUAGE plpgsql AS $$
BEGIN
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
END $$;

-- Runs a statement that must be refused at the commit and not before, and by the rule meant: expected is part of the error (its code and its
-- words). A refused statement changes nothing.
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

-- The ID of wallet n, of top-up t, and of movement m.
CREATE FUNCTION pg_temp.id(n INTEGER) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$ SELECT ('e0460000-0000-0000-0000-' || lpad(n::TEXT, 12, '0'))::UUID $$;
CREATE FUNCTION pg_temp.top_up_id(t INTEGER) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$ SELECT ('e0460000-0000-0000-0001-' || lpad(t::TEXT, 12, '0'))::UUID $$;
CREATE FUNCTION pg_temp.movement_id(m INTEGER) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$ SELECT ('e0460000-0000-0000-0002-' || lpad(m::TEXT, 12, '0'))::UUID $$;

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
      FROM entry, jsonb_each_text(p_lines) AS line;
$$;

-- Movement m, the next one of wallet n, with its balance and its entry in the books. Nothing here says where the money came from.
CREATE FUNCTION pg_temp.move(n INTEGER, m INTEGER, p_kind TEXT, p_change NUMERIC) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.movement (movement_id, wallet_id, asset_key, number, kind, change, balance_after, description, request_id, occurred_at)
    SELECT pg_temp.movement_id(m), wallet_id, asset_key, movement_count + 1, p_kind, p_change, amount + p_change, 'Something', 'request-' || m, '2026-12-30T10:05:02Z'
      FROM wallet.balance WHERE wallet_id = pg_temp.id(n);
    UPDATE wallet.balance SET amount = amount + p_change, movement_count = movement_count + 1, row_version = row_version + 1 WHERE wallet_id = pg_temp.id(n);
    SELECT pg_temp.book(pg_temp.movement_id(m), jsonb_build_object('assets:wallet_funds:sandbox-wallet-issuer INR', p_change, 'liabilities:wallet_balances INR', -p_change));
$$;

-- A card pays 100 dollars for 100 rupees in wallet n: top-up t, as far as the money that was taken. It is not in the wallet yet.
CREATE FUNCTION pg_temp.card_pays(n INTEGER, t INTEGER) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.top_up (
        top_up_id, wallet_id, asset_key, amount, fee, tax, market_rate, rate, card_asset_key, charged, offered_at, held_until, status, since, row_version)
    VALUES (pg_temp.top_up_id(t), pg_temp.id(n), 'INR', 100, 0, 0, 1, 1, 'USD', 100, '2026-12-30T10:00:00Z', '2026-12-30T10:10:00Z', 'OFFERED', '2026-12-30T10:00:00Z', 1);
    UPDATE wallet.top_up
       SET status = 'STARTED', card_label = 'Visa ····0000', started_at = '2026-12-30T10:05:00Z', answer_by = '2026-12-30T10:15:00Z', since = '2026-12-30T10:05:00Z', row_version = 2
     WHERE top_up_id = pg_temp.top_up_id(t);
    UPDATE wallet.top_up SET status = 'APPROVED', rail_reference = 'card_' || t, row_version = 3 WHERE top_up_id = pg_temp.top_up_id(t);
    UPDATE wallet.top_up SET status = 'TAKEN', taken_at = '2026-12-30T10:05:01Z', row_version = 4 WHERE top_up_id = pg_temp.top_up_id(t);
    SELECT pg_temp.book(pg_temp.top_up_id(t), '{"assets:wallet_funds:sandbox-wallet-issuer USD": 100, "liabilities:wallet_card_money USD": -100}');
$$;

-- And that is where movement m came from.
CREATE FUNCTION pg_temp.belongs(t INTEGER, m INTEGER) RETURNS VOID LANGUAGE sql AS $$
    UPDATE wallet.top_up SET status = 'ADDED', movement_id = pg_temp.movement_id(m), row_version = 5 WHERE top_up_id = pg_temp.top_up_id(t);
    SELECT pg_temp.book(pg_temp.movement_id(m), '{"liabilities:wallet_card_money USD": 100, "assets:wallet_funds:sandbox-wallet-issuer USD": -100}');
$$;

DO $$
BEGIN
    PERFORM pg_temp.open_wallet(n) FROM generate_series(1, 2) AS n;
    PERFORM pg_temp.commit_now();

    PERFORM pg_temp.commit_must_refuse(
        'money from nowhere', $q$SELECT pg_temp.move(1, 1, 'MONEY_ADDED', 100)$q$, 'WA012 movement e0460000-0000-0000-0002-000000000001 added money that no card paid for');
    PERFORM pg_temp.card_pays(1, 1);
    PERFORM pg_temp.commit_now();
    PERFORM pg_temp.commit_must_refuse('money next to that of a card', $q$SELECT pg_temp.move(1, 1, 'MONEY_ADDED', 100)$q$, 'WA012 movement');
    PERFORM pg_temp.move(1, 1, 'MONEY_ADDED', 100), pg_temp.belongs(1, 1);
    PERFORM pg_temp.commit_now();
    PERFORM pg_temp.commit_must_refuse('the money of a card for a second time', $q$SELECT pg_temp.move(1, 2, 'MONEY_ADDED', 100)$q$, 'WA012 movement');
    RAISE NOTICE 'ok: money gets into a wallet when a card paid for it, and once';

    PERFORM pg_temp.move(1, 2, 'PAYMENT', -30);
    PERFORM pg_temp.commit_now();
    RAISE NOTICE 'ok: spending it takes no card';
END $$;

-- What the gateway added before this rule came.
ALTER TABLE wallet.movement DISABLE TRIGGER movement_is_paid_by_a_card;
SELECT pg_temp.move(2, 3, 'MONEY_ADDED', 50);
SELECT pg_temp.commit_now();
ALTER TABLE wallet.movement ENABLE TRIGGER movement_is_paid_by_a_card;

DO $$
BEGIN
    PERFORM pg_temp.move(2, 4, 'PAYMENT', -20);
    PERFORM pg_temp.commit_now();
    IF (SELECT amount FROM wallet.balance WHERE wallet_id = pg_temp.id(2)) <> 30 THEN
        RAISE EXCEPTION 'FAILED: test money from before could not be spent';
    END IF;
    RAISE NOTICE 'ok: test money from before stays, and can be spent';
END $$;

ROLLBACK;
