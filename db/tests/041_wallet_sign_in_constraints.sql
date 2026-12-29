-- Constraint tests for 041_wallet_sign_in. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/041_wallet_sign_in_constraints.sql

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

-- The ID of the row n of each kind, and 32 bytes with the form of a SHA-256.
CREATE FUNCTION pg_temp.id(n INTEGER) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$ SELECT ('e0410000-0000-0000-0000-' || lpad(n::TEXT, 12, '0'))::UUID $$;
CREATE FUNCTION pg_temp.sha(n INTEGER, bytes INTEGER DEFAULT 32) RETURNS BYTEA LANGUAGE sql IMMUTABLE AS $$ SELECT decode(lpad(n::TEXT, 2 * bytes, '0'), 'hex') $$;

-- A text with the form of a password's hash. It stands for nothing.
CREATE FUNCTION pg_temp.a_hash(iterations TEXT DEFAULT '600000') RETURNS TEXT LANGUAGE sql AS $$
    SELECT 'pbkdf2-sha256:' || iterations || ':' || repeat('s', 22) || ':' || repeat('h', 43) $$;

CREATE FUNCTION pg_temp.open_wallet(n INTEGER, p_name TEXT DEFAULT NULL) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.wallet (wallet_id, holder_name, opened_at) VALUES (pg_temp.id(n), p_name, '2026-12-29T10:00:00Z');
    INSERT INTO wallet.balance (wallet_id, asset_key, issuer, amount, movement_count, row_version)
    VALUES (pg_temp.id(n), 'INR', 'sandbox-wallet-issuer', 0, 0, 1);
$$;

CREATE FUNCTION pg_temp.new_holder(n INTEGER, p_address TEXT DEFAULT NULL, p_password TEXT DEFAULT pg_temp.a_hash()) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.holder (wallet_id, address, password_hash, signed_up_at)
    VALUES (pg_temp.id(n), coalesce(p_address, 'visitor-' || n || '@example.com'), p_password, '2026-12-29T10:00:00Z');
$$;

CREATE FUNCTION pg_temp.new_code(
    n INTEGER,
    p_purpose TEXT DEFAULT 'SIGN_UP',
    p_address TEXT DEFAULT 'maya@example.com',
    p_wallet INTEGER DEFAULT NULL,
    p_password TEXT DEFAULT pg_temp.a_hash(),
    p_ticket BYTEA DEFAULT NULL,
    p_code BYTEA DEFAULT pg_temp.sha(7),
    p_expires_at TIMESTAMPTZ DEFAULT '2026-12-29T10:10:00Z',
    p_wrong_tries INTEGER DEFAULT 0) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.mailed_code (ticket_sha256, purpose, address, wallet_id, password_hash, code_sha256, sent_at, expires_at, wrong_tries)
    VALUES (coalesce(p_ticket, pg_temp.sha(n)), p_purpose, p_address, pg_temp.id(p_wallet), p_password, p_code, '2026-12-29T10:00:00Z', p_expires_at, p_wrong_tries);
$$;

CREATE FUNCTION pg_temp.new_session(
    n INTEGER,
    p_wallet INTEGER DEFAULT 1,
    p_token BYTEA DEFAULT NULL,
    p_fingerprint BYTEA DEFAULT pg_temp.sha(5),
    p_last_seen_at TIMESTAMPTZ DEFAULT '2026-12-29T10:00:00Z',
    p_expires_at TIMESTAMPTZ DEFAULT '2026-12-29T22:00:00Z',
    p_ended_at TIMESTAMPTZ DEFAULT NULL) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.holder_session (session_id, token_sha256, wallet_id, credential_fingerprint, created_at, last_seen_at, expires_at, ended_at)
    VALUES (pg_temp.id(n), coalesce(p_token, pg_temp.sha(n)), pg_temp.id(p_wallet), p_fingerprint, '2026-12-29T10:00:00Z', p_last_seen_at, p_expires_at, p_ended_at);
$$;

-- What may be left out ---------------------------------------------------------------------------

DO $$
DECLARE
    may_be_missing TEXT;
BEGIN
    SELECT string_agg(table_name || '.' || column_name, ', ' ORDER BY table_name, column_name) INTO may_be_missing
    FROM information_schema.columns
    WHERE table_schema = 'wallet' AND table_name IN ('holder', 'mailed_code', 'holder_guard', 'holder_session', 'holder_access_event') AND is_nullable = 'YES';
    IF may_be_missing IS DISTINCT FROM
        'holder.frozen_by_holder_at, holder.frozen_by_staff_at, holder_access_event.session_id, holder_guard.locked_until, holder_session.ended_at, mailed_code.closed_at, mailed_code.password_hash, mailed_code.wallet_id' THEN
        RAISE EXCEPTION 'FAILED: these may be missing: %', may_be_missing;
    END IF;
    RAISE NOTICE 'ok: only what is not always known may be left out';
END $$;

-- Who has which wallet --------------------------------------------------------------------------

DO $$
DECLARE
    change TEXT := 'UPDATE wallet.holder SET row_version = row_version + 1, %s WHERE wallet_id = pg_temp.id(1)';
    longest TEXT := repeat('n', 64) || '@' || repeat('d', 185) || '.com';
    bad TEXT;
BEGIN
    PERFORM pg_temp.open_wallet(1);
    PERFORM pg_temp.open_wallet(2);
    PERFORM pg_temp.open_wallet(3, 'Test visitor 0001');
    PERFORM pg_temp.must_refuse('a wallet with an empty name', $q$SELECT pg_temp.open_wallet(9, '')$q$, 'wallet_holder_name_check');
    RAISE NOTICE 'ok: a wallet needs no name, and one that it has says something';

    PERFORM pg_temp.must_refuse('somebody without a wallet', 'SELECT pg_temp.new_holder(9)', 'holder_wallet_id_fkey');
    PERFORM pg_temp.new_holder(1, 'maya@example.com');
    PERFORM pg_temp.must_refuse('a second person for a wallet', 'SELECT pg_temp.new_holder(1)', 'holder_pkey');
    PERFORM pg_temp.must_refuse('a second wallet for an address', $q$SELECT pg_temp.new_holder(2, 'maya@example.com')$q$, 'holder_address_key');
    RAISE NOTICE 'ok: each person has one wallet, and each wallet one person';

    FOREACH bad IN ARRAY ARRAY[
        '', 'maya', '@example.com', 'maya@', 'Maya@example.com', 'maya@Example.com', 'ma ya@example.com', 'maya@exam ple.com', ' maya@example.com', 'maya@example.com ',
        E'maya@example.com\n', E'ma\nya@example.com', E'ma\tya@example.com', E'ma\x01ya@example.com', 'maya@iyer@example.com', 'maya@exam_ple.com',
        repeat('n', 65) || '@example.com', repeat('n', 64) || '@' || repeat('d', 186) || '.com'] LOOP
        PERFORM pg_temp.must_refuse('the address ' || bad, format('SELECT pg_temp.new_holder(2, %L)', bad), 'holder_address_check');
        PERFORM pg_temp.must_refuse('a code to the address ' || bad, format('SELECT pg_temp.new_code(1, p_address => %L)', bad), 'mailed_code_address_check');
    END LOOP;
    IF length(longest) <> 254 THEN
        RAISE EXCEPTION 'FAILED: the longest address has % characters', length(longest);
    END IF;
    PERFORM pg_temp.new_holder(2, longest);
    PERFORM pg_temp.new_code(1, p_address => longest);
    RAISE NOTICE 'ok: an address is written in one way, and no longer than one can be';

    FOREACH bad IN ARRAY ARRAY['monsoon in the western ghats', '', pg_temp.a_hash('0'), pg_temp.a_hash('many'), pg_temp.a_hash() || 'h', left(pg_temp.a_hash(), -1), ' ' || pg_temp.a_hash()] LOOP
        PERFORM pg_temp.must_refuse('the password ' || bad, format('SELECT pg_temp.new_holder(3, p_password => %L)', bad), 'holder_password_hash_check');
        PERFORM pg_temp.must_refuse('a code with the password ' || bad, format('SELECT pg_temp.new_code(2, p_password => %L)', bad), 'mailed_code_password_hash_check');
    END LOOP;
    RAISE NOTICE 'ok: a password is only ever stored as its hash';

    PERFORM pg_temp.must_refuse('a wallet given to somebody else', format(change, 'wallet_id = pg_temp.id(3)'), 'WA006 wallet');
    PERFORM pg_temp.must_refuse('another day of signing up', format(change, $q$signed_up_at = signed_up_at - interval '1 day'$q$), 'WA006 wallet');
    EXECUTE format(change, $q$address = 'maya.iyer@example.com', password_hash = pg_temp.a_hash('700000')$q$);
    RAISE NOTICE 'ok: a wallet stays with whoever signed up for it, who may change what they sign in with';

    PERFORM pg_temp.must_refuse('somebody forgotten', 'DELETE FROM wallet.holder WHERE wallet_id = pg_temp.id(1)', 'LG003 wallet.holder is');
    PERFORM pg_temp.must_refuse('everybody forgotten', 'TRUNCATE wallet.holder CASCADE', 'LG003 wallet.holder is');
    RAISE NOTICE 'ok: nobody is forgotten by mistake';
END $$;

-- The codes that were mailed --------------------------------------------------------------------

DO $$
DECLARE
    change TEXT := 'UPDATE wallet.mailed_code SET %s WHERE ticket_sha256 = pg_temp.sha(2)';
    bad TEXT;
BEGIN
    PERFORM pg_temp.must_refuse('a ticket that is not a SHA-256', 'SELECT pg_temp.new_code(2, p_ticket => pg_temp.sha(2, 31))', 'mailed_code_ticket_sha256_check');
    PERFORM pg_temp.must_refuse('a code that is not a SHA-256', 'SELECT pg_temp.new_code(2, p_code => pg_temp.sha(7, 3))', 'mailed_code_code_sha256_check');
    PERFORM pg_temp.new_code(2);
    PERFORM pg_temp.must_refuse('a ticket given twice', 'SELECT pg_temp.new_code(2)', 'mailed_code_pkey');
    RAISE NOTICE 'ok: a ticket and its code are kept as SHA-256, and each ticket once';

    PERFORM pg_temp.must_refuse('a code for something unknown', $q$SELECT pg_temp.new_code(3, 'PAY')$q$, 'ck_mailed_code_purpose');
    PERFORM pg_temp.must_refuse('signing up without a password', 'SELECT pg_temp.new_code(3, p_password => NULL)', 'ck_mailed_code_purpose');
    PERFORM pg_temp.must_refuse('signing up for a wallet there is', 'SELECT pg_temp.new_code(3, p_wallet => 1)', 'ck_mailed_code_purpose');
    PERFORM pg_temp.must_refuse('signing in to no wallet', $q$SELECT pg_temp.new_code(3, 'SIGN_IN', p_password => NULL)$q$, 'ck_mailed_code_purpose');
    PERFORM pg_temp.must_refuse('signing in with another password', $q$SELECT pg_temp.new_code(3, 'SIGN_IN', p_wallet => 1)$q$, 'ck_mailed_code_purpose');
    PERFORM pg_temp.must_refuse('signing in to a wallet that nobody signed up for', $q$SELECT pg_temp.new_code(3, 'SIGN_IN', p_wallet => 3, p_password => NULL)$q$, 'mailed_code_wallet_id_fkey');
    PERFORM pg_temp.new_code(3, 'SIGN_IN', p_wallet => 1, p_password => NULL);
    RAISE NOTICE 'ok: whoever signs up brings a password and has no wallet yet, and whoever signs in has both';

    PERFORM pg_temp.must_refuse('a code that never worked', $q$SELECT pg_temp.new_code(4, p_expires_at => '2026-12-29T10:00:00Z')$q$, 'ck_mailed_code_times');
    PERFORM pg_temp.must_refuse('fewer than no wrong tries', 'SELECT pg_temp.new_code(4, p_wrong_tries => -1)', 'mailed_code_wrong_tries_check');
    INSERT INTO wallet.mailed_code (ticket_sha256, purpose, address, password_hash, code_sha256, sent_at, expires_at)
    VALUES (pg_temp.sha(4), 'SIGN_UP', 'maya@example.com', pg_temp.a_hash(), pg_temp.sha(7), '2026-12-29T10:00:00Z', '2026-12-29T10:10:00Z');
    IF (SELECT (wrong_tries, closed_at) FROM wallet.mailed_code WHERE ticket_sha256 = pg_temp.sha(4)) IS DISTINCT FROM (0, NULL::TIMESTAMPTZ) THEN
        RAISE EXCEPTION 'FAILED: a code does not start untried';
    END IF;
    RAISE NOTICE 'ok: a code works for some time, and starts untried';

    FOREACH bad IN ARRAY ARRAY[
        'ticket_sha256 = pg_temp.sha(9)', $q$purpose = 'SIGN_IN'$q$, $q$purpose = 'SIGN_IN', wallet_id = pg_temp.id(1), password_hash = NULL$q$, $q$address = 'ravi@example.com'$q$,
        $q$password_hash = pg_temp.a_hash('700000')$q$, 'code_sha256 = pg_temp.sha(8)', $q$sent_at = sent_at - interval '1 hour'$q$, $q$expires_at = expires_at + interval '1 hour'$q$] LOOP
        PERFORM pg_temp.must_refuse('a code changed: ' || bad, format(change, bad), 'WA006 a mailed code');
        PERFORM pg_temp.must_refuse('a code changed as it is tried: ' || bad, format(change, bad || ', wrong_tries = wrong_tries + 1'), 'WA006 a mailed code');
    END LOOP;
    PERFORM pg_temp.must_refuse('another wallet for a code', 'UPDATE wallet.mailed_code SET wallet_id = pg_temp.id(2) WHERE ticket_sha256 = pg_temp.sha(3)', 'WA006 a mailed code');
    EXECUTE format(change, 'wrong_tries = 2');
    PERFORM pg_temp.must_refuse('a try taken back', format(change, 'wrong_tries = 1'), 'WA006 a mailed code');
    EXECUTE format(change, 'closed_at = now()');
    PERFORM pg_temp.must_refuse('a used code that works again', format(change, 'closed_at = NULL'), 'WA006 a mailed code');
    PERFORM pg_temp.must_refuse('a used code tried again', format(change, 'wrong_tries = 3'), 'WA006 a mailed code');
    RAISE NOTICE 'ok: a code can only be tried, and used once';

    DELETE FROM wallet.mailed_code WHERE ticket_sha256 = pg_temp.sha(2);
    RAISE NOTICE 'ok: a code can be forgotten, and the address with it';
END $$;

-- Sign-in state, sessions and the log -----------------------------------------------------------

DO $$
DECLARE
    change TEXT := 'UPDATE wallet.holder_session SET %s WHERE session_id = pg_temp.id(1)';
    logging TEXT := 'INSERT INTO wallet.holder_access_event (wallet_id, kind, occurred_at, session_id) VALUES (pg_temp.id(%s), %L, now(), %s)';
    part TEXT;
BEGIN
    INSERT INTO wallet.holder_guard (wallet_id) VALUES (pg_temp.id(1));
    IF (SELECT (failed_attempts, locked_until, last_totp_step, wrong_passwords) FROM wallet.holder_guard WHERE wallet_id = pg_temp.id(1)) IS DISTINCT FROM (0, NULL::TIMESTAMPTZ, 0::BIGINT, 0) THEN
        RAISE EXCEPTION 'FAILED: sign-in state does not start at nothing';
    END IF;
    PERFORM pg_temp.must_refuse('sign-in state of a wallet that nobody signed up for', 'INSERT INTO wallet.holder_guard (wallet_id) VALUES (pg_temp.id(3))', 'holder_guard_wallet_id_fkey');
    PERFORM pg_temp.must_refuse('fewer than no failures', 'UPDATE wallet.holder_guard SET failed_attempts = -1', 'holder_guard_failed_attempts_check');
    PERFORM pg_temp.must_refuse('fewer than no wrong passwords', 'UPDATE wallet.holder_guard SET wrong_passwords = -1', 'holder_guard_wrong_passwords_check');
    PERFORM pg_temp.must_refuse('a code of an authenticator', 'UPDATE wallet.holder_guard SET last_totp_step = 1', 'holder_guard_last_totp_step_check');
    RAISE NOTICE 'ok: sign-in state starts at nothing, never goes below it, and knows no authenticator';

    PERFORM pg_temp.must_refuse('a session for a wallet that nobody signed up for', 'SELECT pg_temp.new_session(9, 3)', 'holder_session_wallet_id_fkey');
    PERFORM pg_temp.must_refuse('a session with a short token hash', 'SELECT pg_temp.new_session(9, p_token => pg_temp.sha(9, 31))', 'holder_session_token_sha256_check');
    PERFORM pg_temp.must_refuse('a session with a short fingerprint', 'SELECT pg_temp.new_session(9, p_fingerprint => pg_temp.sha(9, 31))', 'holder_session_credential_fingerprint_check');
    PERFORM pg_temp.must_refuse('a session used before it began', $q$SELECT pg_temp.new_session(9, p_last_seen_at => '2026-12-29T09:59:59Z')$q$, 'ck_holder_session_times');
    PERFORM pg_temp.must_refuse('a session over as it begins', $q$SELECT pg_temp.new_session(9, p_expires_at => '2026-12-29T10:00:00Z')$q$, 'ck_holder_session_times');
    PERFORM pg_temp.must_refuse('a session ended before it began', $q$SELECT pg_temp.new_session(9, p_ended_at => '2026-12-29T09:59:59Z')$q$, 'ck_holder_session_times');
    PERFORM pg_temp.new_session(1);
    PERFORM pg_temp.must_refuse('two sessions with one token', 'SELECT pg_temp.new_session(9, p_token => pg_temp.sha(1))', 'holder_session_token_sha256_key');
    RAISE NOTICE 'ok: a session is of somebody who signed up, found by the SHA-256 of its own token, with times in order';

    FOREACH part IN ARRAY ARRAY[
        'session_id = pg_temp.id(9)', 'token_sha256 = pg_temp.sha(9)', 'wallet_id = pg_temp.id(2)', 'credential_fingerprint = pg_temp.sha(9)',
        $q$created_at = created_at - interval '1 hour'$q$, $q$expires_at = expires_at + interval '1 hour'$q$] LOOP
        PERFORM pg_temp.must_refuse('a session changed: ' || part, format(change, part), 'WA005 a session of a person');
    END LOOP;
    EXECUTE format(change, $q$last_seen_at = '2026-12-29T10:10:00Z'$q$);
    PERFORM pg_temp.must_refuse('a session used earlier than it was', format(change, $q$last_seen_at = '2026-12-29T10:05:00Z'$q$), 'WA005 a session of a person');
    EXECUTE format(change, $q$ended_at = '2026-12-29T10:20:00Z'$q$);
    PERFORM pg_temp.must_refuse('an ended session opened again', format(change, 'ended_at = NULL'), 'WA005 a session of a person');
    PERFORM pg_temp.must_refuse('an ended session used', format(change, $q$last_seen_at = '2026-12-29T10:30:00Z'$q$), 'WA005 a session of a person');
    PERFORM pg_temp.must_refuse('a session deleted', 'DELETE FROM wallet.holder_session WHERE session_id = pg_temp.id(1)', 'LG003 wallet.holder_session is');
    PERFORM pg_temp.must_refuse('the sessions truncated', 'TRUNCATE wallet.holder_session CASCADE', 'LG003 wallet.holder_session is');
    RAISE NOTICE 'ok: a session can only be used, then ended once, and stays as evidence';

    PERFORM pg_temp.must_refuse('a sign-in to a wallet that nobody signed up for logged', format(logging, 3, 'SIGN_IN_FAILED', 'NULL'), 'holder_access_event_wallet_id_fkey');
    PERFORM pg_temp.must_refuse('something unknown logged', format(logging, 1, 'WRONG_PASSWORD', 'NULL'), 'holder_access_event_kind_check');
    PERFORM pg_temp.must_refuse('a session there is none of logged', format(logging, 1, 'SIGNED_IN', 'pg_temp.id(9)'), 'holder_access_event_session_id_fkey');
    FOREACH part IN ARRAY ARRAY['SIGNED_IN', 'SIGNED_OUT'] LOOP
        PERFORM pg_temp.must_refuse(part || ' logged without its session', format(logging, 1, part, 'NULL'), 'ck_holder_access_event_session');
        EXECUTE format(logging, 1, part, 'pg_temp.id(1)');
    END LOOP;
    FOREACH part IN ARRAY ARRAY['SIGN_IN_FAILED', 'LOCKED_OUT', 'SIGN_IN_BLOCKED'] LOOP
        PERFORM pg_temp.must_refuse(part || ' logged with a session', format(logging, 1, part, 'pg_temp.id(1)'), 'ck_holder_access_event_session');
        EXECUTE format(logging, 1, part, 'NULL');
    END LOOP;
    RAISE NOTICE 'ok: the log says what happened to which wallet, and names the session of a sign-in and a sign-out';

    PERFORM pg_temp.must_refuse('the log changed', 'UPDATE wallet.holder_access_event SET occurred_at = now()', 'LG003 wallet.holder_access_event is');
    PERFORM pg_temp.must_refuse('an entry of the log deleted', 'DELETE FROM wallet.holder_access_event WHERE wallet_id = pg_temp.id(1)', 'LG003 wallet.holder_access_event is');
    PERFORM pg_temp.must_refuse('the log truncated', 'TRUNCATE wallet.holder_access_event', 'LG003 wallet.holder_access_event is');
    RAISE NOTICE 'ok: the log is append-only';
END $$;

ROLLBACK;
