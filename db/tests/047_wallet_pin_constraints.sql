-- Constraint tests for 047_wallet_pin. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/047_wallet_pin_constraints.sql

BEGIN;

INSERT INTO gateway.asset (asset_key, kind, code, network, scale, network_fee_asset_key, name) VALUES
    ('INR', 'FIAT', 'INR', NULL, 2, NULL, 'Indian Rupee')
ON CONFLICT (asset_key) DO NOTHING;

-- Runs a statement that must be refused, and by the rule meant: expected is part of the error (the code of a trigger's rule and its
-- words, or the name of a constraint). A refused statement changes nothing.
CREATE FUNCTION pg_temp.must_refuse(what TEXT, statement TEXT, expected TEXT) RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    refusal TEXT;
BEGIN
    BEGIN
        EXECUTE statement;
        SET CONSTRAINTS ALL IMMEDIATE; -- what is looked at when a transaction ends
    EXCEPTION WHEN OTHERS THEN
        refusal := SQLSTATE || ' ' || SQLERRM;
    END;
    SET CONSTRAINTS ALL DEFERRED;
    IF refusal IS NULL THEN
        RAISE EXCEPTION 'FAILED: % (accepted: %)', what, statement;
    END IF;
    IF position(expected IN refusal) = 0 THEN
        RAISE EXCEPTION 'FAILED: % (refused by another rule: %)', what, refusal;
    END IF;
END $$;

-- Runs statements that must be accepted, also by what is looked at when a transaction ends.
CREATE FUNCTION pg_temp.must_accept(statement TEXT) RETURNS VOID LANGUAGE plpgsql AS $$
BEGIN
    EXECUTE statement;
    SET CONSTRAINTS ALL IMMEDIATE;
    SET CONSTRAINTS ALL DEFERRED;
END $$;

-- The ID of the row n.
CREATE FUNCTION pg_temp.id(n INTEGER) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$ SELECT ('e0470000-0000-0000-0000-' || lpad(n::TEXT, 12, '0'))::UUID $$;

-- What is kept of a PIN: 38 characters is the least that encrypting nothing at all gives.
CREATE FUNCTION pg_temp.kept(letter TEXT) RETURNS TEXT LANGUAGE sql IMMUTABLE AS $$ SELECT 'v1.0123abcd.' || repeat(letter, 38) $$;

-- Somebody with a wallet, who signed up on 1 March 2026 at noon in India.
CREATE FUNCTION pg_temp.sign_up(n INTEGER) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.wallet (wallet_id, opened_at) VALUES (pg_temp.id(n), '2026-03-01T06:30:00Z');
    INSERT INTO wallet.balance (wallet_id, asset_key, issuer, amount, movement_count, row_version)
    VALUES (pg_temp.id(n), 'INR', 'sandbox-wallet-issuer', 0, 0, 1);
    INSERT INTO wallet.holder (wallet_id, address, password_hash, signed_up_at)
    VALUES (pg_temp.id(n), 'visitor-' || n || '@example.com', 'pbkdf2-sha256:600000:' || repeat('s', 22) || ':' || repeat('h', 43), '2026-03-01T06:30:00Z');
$$;

-- Changes the person with wallet n.
CREATE FUNCTION pg_temp.change(n INTEGER, change TEXT) RETURNS TEXT LANGUAGE sql IMMUTABLE AS $$
    SELECT format('UPDATE wallet.holder SET row_version = row_version + 1, %s WHERE wallet_id = pg_temp.id(%s)', change, n);
$$;

-- Remembers the phone n for a wallet. Its secret has the byte n 32 times, unless another one is given.
CREATE FUNCTION pg_temp.remember(n INTEGER, p_wallet INTEGER DEFAULT 1, p_secret BYTEA DEFAULT NULL) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.phone (phone_id, wallet_id, secret_sha256, remembered_at)
    VALUES (pg_temp.id(n), pg_temp.id(p_wallet), coalesce(p_secret, decode(repeat(lpad(to_hex(n), 2, '0'), 32), 'hex')), '2026-03-01T08:00:00Z');
$$;

-- What may be left out ---------------------------------------------------------------------------

DO $$
BEGIN
    IF EXISTS (SELECT FROM information_schema.columns WHERE table_schema = 'wallet' AND table_name = 'phone' AND is_nullable = 'YES') THEN
        RAISE EXCEPTION 'FAILED: something about a phone may be missing';
    END IF;
    RAISE NOTICE 'ok: nothing about a phone may be left out';
END $$;

-- The PIN ---------------------------------------------------------------------------------------

DO $$
DECLARE
    bad TEXT;
BEGIN
    PERFORM pg_temp.sign_up(1);
    IF (SELECT (wrong_pins, pin IS NULL) IS DISTINCT FROM (0, TRUE) FROM wallet.holder WHERE wallet_id = pg_temp.id(1)) THEN
        RAISE EXCEPTION 'FAILED: somebody who has just signed up has a PIN, or entered a wrong one';
    END IF;

    -- 123456, its hash, and things that only look encrypted.
    FOREACH bad IN ARRAY ARRAY[
        '123456', '', 'pbkdf2-sha256:20000:' || repeat('s', 22) || ':' || repeat('h', 43), 'v1.0123abcd.' || repeat('x', 37), 'v1.0123ABCD.' || repeat('x', 38),
        'v1.0123abc.' || repeat('x', 38), 'v2.0123abcd.' || repeat('x', 38), 'v1.0123abcd.' || repeat('+', 38), pg_temp.kept('x') || E'\n', ' ' || pg_temp.kept('x')] LOOP
        PERFORM pg_temp.must_refuse('the PIN ' || bad,
            pg_temp.change(1, format($q$pin = %L, pin_chosen_at = '2026-03-01T07:00:00Z'$q$, bad)), 'holder_pin_check');
    END LOOP;
    RAISE NOTICE 'ok: a PIN is kept only encrypted';

    PERFORM pg_temp.must_refuse('a PIN chosen at no time', pg_temp.change(1, 'pin = pg_temp.kept(''x'')'), 'ck_holder_pin');
    PERFORM pg_temp.must_refuse('a time without a PIN', pg_temp.change(1, $q$pin_chosen_at = '2026-03-01T07:00:00Z'$q$), 'ck_holder_pin');
    PERFORM pg_temp.must_refuse('wrong tries without a PIN', pg_temp.change(1, 'wrong_pins = 1'), 'ck_holder_pin');
    PERFORM pg_temp.must_refuse('no PIN, but blocked', pg_temp.change(1, $q$wrong_pins = 1, pin_blocked_at = '2026-03-01T07:10:00Z'$q$), 'ck_holder_pin');
    PERFORM pg_temp.must_accept(pg_temp.change(1, $q$pin = pg_temp.kept('x'), pin_chosen_at = '2026-03-01T07:00:00Z'$q$));
    PERFORM pg_temp.must_refuse('fewer wrong tries than none', pg_temp.change(1, 'wrong_pins = -1'), 'holder_wrong_pins_check');
    PERFORM pg_temp.must_refuse('unknown wrong tries', pg_temp.change(1, 'wrong_pins = NULL'), 'null value in column "wrong_pins"');
    PERFORM pg_temp.must_refuse('blocked without a wrong try', pg_temp.change(1, $q$pin_blocked_at = '2026-03-01T07:10:00Z'$q$), 'ck_holder_pin');
    RAISE NOTICE 'ok: who has a PIN chose it at some time, and only wrong tries block it';

    PERFORM pg_temp.must_accept(pg_temp.change(1, 'wrong_pins = 4'));
    PERFORM pg_temp.must_accept(pg_temp.change(1, 'wrong_pins = 0')); -- the right one came
    PERFORM pg_temp.must_accept(pg_temp.change(1, $q$wrong_pins = 5, pin_blocked_at = '2026-03-01T07:10:00Z'$q$));
    FOREACH bad IN ARRAY ARRAY[
        'pin_blocked_at = NULL', 'wrong_pins = 1', 'pin_blocked_at = NULL, wrong_pins = 0', 'wrong_pins = 6', $q$pin_blocked_at = '2026-03-01T07:10:01Z'$q$,
        $q$pin = pg_temp.kept('y'), pin_blocked_at = NULL$q$] LOOP
        PERFORM pg_temp.must_refuse('a blocked PIN with ' || bad, pg_temp.change(1, bad), 'WA013 wallet e0470000-0000-0000-0000-000000000001: a PIN that is blocked');
    END LOOP;
    PERFORM pg_temp.must_accept(pg_temp.change(1, $q$pin = pg_temp.kept('y')$q$)); -- the same PIN, encrypted with another key
    PERFORM pg_temp.must_accept(pg_temp.change(1, 'sign_outs = sign_outs + 1'));
    PERFORM pg_temp.must_accept(pg_temp.change(1, $q$pin = pg_temp.kept('z'), pin_chosen_at = '2026-03-01T07:20:00Z', wrong_pins = 0, pin_blocked_at = NULL$q$));
    RAISE NOTICE 'ok: a PIN that is blocked stays so until another one is chosen';
END $$;

-- The phones ------------------------------------------------------------------------------------

DO $$
DECLARE
    change TEXT;
BEGIN
    PERFORM pg_temp.sign_up(2);
    PERFORM pg_temp.must_refuse('a phone of nobody', 'SELECT pg_temp.remember(10, 9)', 'WA013 wallet e0470000-0000-0000-0000-000000000009: without a PIN');
    PERFORM pg_temp.must_refuse('a phone without a PIN', 'SELECT pg_temp.remember(10, 2)', 'WA013 wallet e0470000-0000-0000-0000-000000000002: without a PIN');
    PERFORM pg_temp.must_accept(pg_temp.change(2, $q$pin = pg_temp.kept('x'), pin_chosen_at = '2026-03-01T07:00:00Z', wrong_pins = 5, pin_blocked_at = '2026-03-01T07:10:00Z'$q$));
    PERFORM pg_temp.must_refuse('a phone with a PIN that is blocked', 'SELECT pg_temp.remember(10, 2)', 'WA013 wallet e0470000-0000-0000-0000-000000000002: without a PIN');
    PERFORM pg_temp.must_accept(pg_temp.change(2, $q$pin_chosen_at = '2026-03-01T07:20:00Z', wrong_pins = 4, pin_blocked_at = NULL$q$));
    PERFORM pg_temp.must_accept('SELECT pg_temp.remember(10, 2)');
    ALTER TABLE wallet.phone DISABLE TRIGGER phone_guard;
    PERFORM pg_temp.must_refuse('a phone of nobody, without the guard', 'SELECT pg_temp.remember(11, 9)', 'phone_wallet_id_fkey');
    ALTER TABLE wallet.phone ENABLE TRIGGER phone_guard;
    RAISE NOTICE 'ok: only a wallet with a PIN that works remembers a phone';

    PERFORM pg_temp.must_refuse('a short secret', $q$SELECT pg_temp.remember(11, 1, decode(repeat('ab', 31), 'hex'))$q$, 'phone_secret_sha256_check');
    PERFORM pg_temp.must_refuse('a long secret', $q$SELECT pg_temp.remember(11, 1, decode(repeat('ab', 33), 'hex'))$q$, 'phone_secret_sha256_check');
    PERFORM pg_temp.must_refuse('a phone remembered twice', 'SELECT pg_temp.remember(10, 1, sha256(''other''))', 'phone_pkey');
    PERFORM pg_temp.must_refuse('a secret that two phones have', $q$SELECT pg_temp.remember(11, 1, (SELECT secret_sha256 FROM wallet.phone))$q$, 'phone_secret_sha256_key');
    FOREACH change IN ARRAY ARRAY[
        'phone_id = pg_temp.id(11)', 'wallet_id = pg_temp.id(1)', $q$secret_sha256 = sha256('other')$q$, 'remembered_at = now()', 'phone_number = DEFAULT'] LOOP
        PERFORM pg_temp.must_refuse('another phone: ' || change, 'UPDATE wallet.phone SET ' || change, 'WA013 phone e0470000-0000-0000-0000-000000000010: a phone is remembered or');
    END LOOP;
    RAISE NOTICE 'ok: a phone has a secret of its own, and is never changed';

    PERFORM pg_temp.must_accept('SELECT pg_temp.remember(13, 1); SELECT pg_temp.remember(12, 1)');
    IF (SELECT array_agg(phone_id ORDER BY phone_number) FROM wallet.phone WHERE wallet_id = pg_temp.id(1)) IS DISTINCT FROM ARRAY[pg_temp.id(13), pg_temp.id(12)] THEN
        RAISE EXCEPTION 'FAILED: two phones remembered at the same instant are not in the order they were remembered in';
    END IF;
    RAISE NOTICE 'ok: phones keep the order they were remembered in';
END $$;

-- Signing everybody out -------------------------------------------------------------------------

DO $$
BEGIN
    IF NOT (SELECT tginitdeferred FROM pg_trigger WHERE tgname = 'holder_phones_are_forgotten') THEN
        RAISE EXCEPTION 'FAILED: a wallet can be frozen only after its phones were forgotten';
    END IF;
    PERFORM pg_temp.must_accept(pg_temp.change(1, 'wrong_pins = 1')); -- any other change leaves the phones alone
    PERFORM pg_temp.must_refuse('a freeze that leaves the phones',
        pg_temp.change(1, $q$sign_outs = sign_outs + 1, frozen_by_holder_at = '2026-03-02T00:00:00Z'$q$), 'WA013 wallet e0470000-0000-0000-0000-000000000001: a phone is remembered although');
    PERFORM pg_temp.must_refuse('a freeze that leaves one of two phones',
        pg_temp.change(1, 'sign_outs = sign_outs + 1') || '; DELETE FROM wallet.phone WHERE phone_id = pg_temp.id(12)', 'WA013 wallet e0470000-0000-0000-0000-000000000001: a phone is');
    PERFORM pg_temp.must_accept(pg_temp.change(1, 'sign_outs = sign_outs + 1') || '; DELETE FROM wallet.phone WHERE wallet_id = pg_temp.id(1)');
    IF (SELECT count(*) FROM wallet.phone WHERE wallet_id = pg_temp.id(2)) <> 1 THEN
        RAISE EXCEPTION 'FAILED: a freeze made somebody else''s phone forgotten';
    END IF;
    RAISE NOTICE 'ok: whoever signs everybody out of a wallet forgets its phones, and nobody else''s';
END $$;

-- The history -----------------------------------------------------------------------------------

DO $$
DECLARE
    act CONSTANT TEXT := $q$INSERT INTO wallet.holder_action (wallet_id, sequence, action, reviewer, reason, check_id, occurred_at)
                            VALUES (pg_temp.id(1), %s, %L, %L, %L, %L, '2026-03-01T08:00:00Z')$q$;
    action TEXT;
    n INTEGER := 0;
BEGIN
    FOREACH action IN ARRAY ARRAY['PIN_CHOSEN', 'PIN_BLOCKED', 'PHONE_REMEMBERED', 'PHONE_FORGOTTEN'] LOOP
        n := n + 1;
        PERFORM pg_temp.must_accept(format(act, n, action, NULL, NULL, NULL));
        PERFORM pg_temp.must_refuse(action || ' by staff', format(act, 9, action, 'asha', 'Yes', NULL), 'ck_holder_action_who');
        PERFORM pg_temp.must_refuse(action || ' with papers', format(act, 9, action, NULL, NULL, pg_temp.id(99)), 'ck_holder_action_who');
    END LOOP;
    RAISE NOTICE 'ok: the history says what somebody did with their PIN and their phones, and that it was not staff';
END $$;

ROLLBACK;
