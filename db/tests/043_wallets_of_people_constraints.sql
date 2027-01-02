-- Constraint tests for 043_wallets_of_people. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/043_wallets_of_people_constraints.sql

BEGIN;

-- What is checked here came before 046, when money could be added without a card. It is looked at by itself, without the steps of a card's
-- payment.
ALTER TABLE wallet.movement DISABLE TRIGGER movement_is_paid_by_a_card;

INSERT INTO gateway.asset (asset_key, kind, code, network, scale, network_fee_asset_key, name) VALUES
    ('INR', 'FIAT', 'INR', NULL, 2, NULL, 'Indian Rupee')
ON CONFLICT (asset_key) DO NOTHING;

CREATE FUNCTION pg_temp.id(n INTEGER) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$ SELECT ('e0430000-0000-0000-0000-' || lpad(n::TEXT, 12, '0'))::UUID $$;

CREATE FUNCTION pg_temp.open_wallet(n INTEGER) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.wallet (wallet_id, opened_at) VALUES (pg_temp.id(n), '2026-12-29T10:00:00Z');
    INSERT INTO wallet.balance (wallet_id, asset_key, issuer, amount, movement_count, row_version)
    VALUES (pg_temp.id(n), 'INR', 'sandbox-wallet-issuer', 0, 0, 1);
$$;

CREATE FUNCTION pg_temp.new_holder(n INTEGER) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.holder (wallet_id, address, password_hash, signed_up_at)
    VALUES (pg_temp.id(n), 'visitor-' || n || '@example.com', 'pbkdf2-sha256:600000:' || repeat('s', 22) || ':' || repeat('h', 43), '2026-12-29T10:00:00Z');
$$;

CREATE FUNCTION pg_temp.approve(n INTEGER) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.person_check (
        check_id, wallet_id, status, passport, visa, provider, reference, person_reference, person_name, nationality, visa_until, findings, sent_at, since)
    VALUES (pg_temp.id(n), pg_temp.id(n), 'UNDER_REVIEW', 'XXXX0001', 'XXXX0030', 'a-company', 'check-' || n, 'person-' || n, 'Maya Testperson', 'UTO',
            '2027-01-27', '{}', '2026-12-29T10:00:00Z', '2026-12-29T10:00:00Z');
    UPDATE wallet.person_check SET status = 'APPROVED' WHERE check_id = pg_temp.id(n);
    INSERT INTO wallet.holder_action (wallet_id, sequence, action, reviewer, reason, check_id, occurred_at)
    VALUES (pg_temp.id(n), 1, 'PAPERS_APPROVED', 'asha', 'Saw both papers', pg_temp.id(n), '2026-12-29T10:00:00Z');
$$;

-- Adds a rupee to a wallet that is empty.
CREATE FUNCTION pg_temp.add_a_rupee(n INTEGER) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.movement (movement_id, wallet_id, asset_key, number, kind, change, balance_after, description, request_id, occurred_at)
    VALUES (pg_temp.id(100 + n), pg_temp.id(n), 'INR', 1, 'MONEY_ADDED', 1, 1, 'Test money', 'request-1', '2026-12-29T10:00:00Z');
$$;

-- What was left behind --------------------------------------------------------------------------

DO $$
BEGIN
    IF to_regclass('wallet.session') IS NOT NULL OR to_regproc('wallet.guard_session') IS NOT NULL THEN
        RAISE EXCEPTION 'FAILED: a wallet can still be opened without signing in';
    END IF;
    IF (SELECT string_agg(column_name, ', ' ORDER BY ordinal_position) FROM information_schema.columns
        WHERE table_schema = 'wallet' AND table_name = 'wallet') <> 'wallet_id, opened_at' THEN
        RAISE EXCEPTION 'FAILED: a wallet says more than when it was opened';
    END IF;
    RAISE NOTICE 'ok: only whoever signed up can open a wallet, and the wallet itself does not say who that is';
END $$;

-- A wallet that is nobody's ----------------------------------------------------------------------

DO $$
DECLARE
    refusal TEXT;
BEGIN
    -- As 040 to 042 left them: nothing is said about wallets that were there before.
    ALTER TABLE wallet.wallet DISABLE TRIGGER wallet_is_somebodys;
    PERFORM pg_temp.open_wallet(1);
    ALTER TABLE wallet.wallet ENABLE TRIGGER wallet_is_somebodys;
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
    BEGIN
        PERFORM pg_temp.add_a_rupee(1);
    EXCEPTION WHEN OTHERS THEN
        refusal := SQLSTATE || ' ' || SQLERRM;
    END;
    IF refusal IS DISTINCT FROM 'WA007 wallet e0430000-0000-0000-0000-000000000001 is nobody''s' THEN
        RAISE EXCEPTION 'FAILED: money in a wallet that is nobody''s (%)', coalesce(refusal, 'accepted');
    END IF;
    RAISE NOTICE 'ok: a wallet from before people signed up stays, and no money moves in it';

    -- That others have a wallet does not make this one theirs.
    PERFORM pg_temp.open_wallet(3);
    PERFORM pg_temp.new_holder(3);
    PERFORM pg_temp.open_wallet(2);
    refusal := NULL;
    BEGIN
        SET CONSTRAINTS ALL IMMEDIATE;
    EXCEPTION WHEN OTHERS THEN
        refusal := SQLSTATE || ' ' || SQLERRM;
    END;
    IF refusal IS DISTINCT FROM 'WA009 wallet e0430000-0000-0000-0000-000000000002 was opened for nobody' THEN
        RAISE EXCEPTION 'FAILED: a new wallet for nobody (%)', coalesce(refusal, 'accepted');
    END IF;

    SET CONSTRAINTS ALL DEFERRED;
    PERFORM pg_temp.new_holder(2);
    PERFORM pg_temp.approve(2);
    PERFORM pg_temp.add_a_rupee(2);
    SET CONSTRAINTS wallet.wallet_is_somebodys IMMEDIATE;
    RAISE NOTICE 'ok: a new wallet is somebody''s when the transaction ends, and money moves once they are approved';
END $$;

ROLLBACK;
