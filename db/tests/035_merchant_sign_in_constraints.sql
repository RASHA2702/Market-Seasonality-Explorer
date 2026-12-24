-- Constraint tests for 035_merchant_sign_in. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/035_merchant_sign_in_constraints.sql

BEGIN;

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

-- The ID of the row n of each kind.
CREATE FUNCTION pg_temp.id(n INTEGER) RETURNS UUID LANGUAGE sql AS $$ SELECT ('d0000000-0000-0000-0000-' || lpad(n::TEXT, 12, '0'))::UUID $$;

CREATE FUNCTION pg_temp.new_invitation(
    n INTEGER,
    merchant TEXT DEFAULT 'merchant-035',
    hash TEXT DEFAULT NULL,
    created_by TEXT DEFAULT 'asha',
    expires_at TIMESTAMPTZ DEFAULT '2026-12-29T00:00:00Z',
    closed_at TIMESTAMPTZ DEFAULT NULL) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.merchant_invitation (invitation_id, client_id, token_sha256, created_at, created_by, expires_at, closed_at)
    VALUES (pg_temp.id(n), merchant, coalesce(hash, lpad(n::TEXT, 64, '0')), '2026-12-22T00:00:00Z', created_by, expires_at, closed_at);
$$;

-- Texts with the form of a password's hash and of an encrypted key. They stand for nothing.
CREATE FUNCTION pg_temp.a_hash(iterations TEXT DEFAULT '600000') RETURNS TEXT LANGUAGE sql AS $$
    SELECT 'pbkdf2-sha256:' || iterations || ':' || repeat('s', 22) || ':' || repeat('h', 43) $$;
CREATE FUNCTION pg_temp.a_key(which TEXT DEFAULT 'k') RETURNS TEXT LANGUAGE sql AS $$ SELECT 'v1.0123abcd.' || repeat(which, 80) $$;

CREATE FUNCTION pg_temp.new_sign_in(
    n INTEGER,
    merchant TEXT DEFAULT 'merchant-035',
    password_hash TEXT DEFAULT pg_temp.a_hash(),
    authenticator_key TEXT DEFAULT pg_temp.a_key(),
    ended_at TIMESTAMPTZ DEFAULT NULL) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.merchant_sign_in (sign_in_id, client_id, password_hash, authenticator_key, set_at, ended_at)
    VALUES (pg_temp.id(n), merchant, password_hash, authenticator_key, '2026-12-22T00:00:00Z', ended_at);
$$;

CREATE FUNCTION pg_temp.new_session(
    n INTEGER,
    merchant TEXT DEFAULT 'merchant-035',
    token BYTEA DEFAULT NULL,
    fingerprint BYTEA DEFAULT decode(repeat('aa', 32), 'hex'),
    last_seen_at TIMESTAMPTZ DEFAULT '2026-12-22T09:00:00Z',
    expires_at TIMESTAMPTZ DEFAULT '2026-12-22T21:00:00Z',
    ended_at TIMESTAMPTZ DEFAULT NULL) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO ops.merchant_session (session_id, token_sha256, client_id, credential_fingerprint, created_at, last_seen_at, expires_at, ended_at)
    VALUES (pg_temp.id(n), coalesce(token, decode(lpad(n::TEXT, 64, '0'), 'hex')), merchant, fingerprint, '2026-12-22T09:00:00Z', last_seen_at, expires_at, ended_at);
$$;

INSERT INTO gateway.api_client (client_id, display_name, key_sha256, role) VALUES ('settings-035', 'x', repeat('3', 64), 'MERCHANT');
INSERT INTO gateway.api_client (client_id, display_name, role, source)
VALUES ('merchant-035', 'x', 'MERCHANT', 'GATEWAY'), ('another-035', 'x', 'MERCHANT', 'GATEWAY');
INSERT INTO gateway.merchant (client_id, name, status, tier, opened_at, row_version)
VALUES ('merchant-035', 'Acme Books', 'ONBOARDING', 'STANDARD', '2026-12-22T00:00:00Z', 1),
       ('another-035', 'Globex Tea', 'ONBOARDING', 'STANDARD', '2026-12-22T00:00:00Z', 1);

-- Invitations -----------------------------------------------------------------------------------

DO $$
DECLARE
    change TEXT := 'UPDATE gateway.merchant_invitation SET %s WHERE invitation_id = pg_temp.id(1)';
    part TEXT;
BEGIN
    PERFORM pg_temp.must_refuse('an invitation of a merchant in the settings', $q$SELECT pg_temp.new_invitation(9, merchant => 'settings-035')$q$, 'merchant_invitation_client_id_fkey');
    RAISE NOTICE 'ok: an invitation is for a merchant the gateway keeps';

    PERFORM pg_temp.must_refuse('an invitation kept as it is', $q$SELECT pg_temp.new_invitation(9, hash => 'mci_' || repeat('x', 60))$q$, 'merchant_invitation_token_sha256_check');
    PERFORM pg_temp.must_refuse('a SHA-256 in capitals', $q$SELECT pg_temp.new_invitation(9, hash => repeat('A', 64))$q$, 'merchant_invitation_token_sha256_check');
    PERFORM pg_temp.must_refuse('an invitation by nobody', $q$SELECT pg_temp.new_invitation(9, created_by => ' ')$q$, 'merchant_invitation_created_by_check');
    PERFORM pg_temp.must_refuse('an invitation that never works', $q$SELECT pg_temp.new_invitation(9, expires_at => '2026-12-22T00:00:00Z')$q$, 'ck_merchant_invitation_times');
    RAISE NOTICE 'ok: an invitation is kept as a SHA-256, with who made it and until when it works';

    PERFORM pg_temp.new_invitation(1);
    PERFORM pg_temp.new_invitation(2, merchant => 'another-035');
    PERFORM pg_temp.must_refuse('a second open invitation', $q$SELECT pg_temp.new_invitation(3)$q$, 'uq_merchant_invitation_open');
    PERFORM pg_temp.must_refuse('one link for two merchants', $q$SELECT pg_temp.new_invitation(3, hash => lpad('2', 64, '0'))$q$, 'merchant_invitation_token_sha256_key');
    RAISE NOTICE 'ok: a merchant has one open invitation, and every link is another one';

    FOREACH part IN ARRAY ARRAY[
        'invitation_id = pg_temp.id(9)', $q$client_id = 'another-035'$q$, $q$token_sha256 = repeat('b', 64)$q$, $q$created_at = created_at - interval '1 day'$q$,
        $q$created_by = 'ravi'$q$, $q$expires_at = expires_at + interval '1 day'$q$] LOOP
        PERFORM pg_temp.must_refuse('an open invitation changed: ' || part, format(change, part), 'LG004 invitation');
        PERFORM pg_temp.must_refuse('an invitation changed as it closed: ' || part, format(change, part || ', closed_at = now()'), 'LG004 invitation');
    END LOOP;
    PERFORM pg_temp.must_refuse('an open invitation written again as it is', format(change, 'closed_at = NULL'), 'LG004 invitation');
    EXECUTE format(change, $q$closed_at = '2026-12-23T00:00:00Z'$q$);
    PERFORM pg_temp.must_refuse('a closed invitation opened again', format(change, 'closed_at = NULL'), 'LG004 invitation');
    PERFORM pg_temp.must_refuse('a closed invitation closed again', format(change, 'closed_at = now()'), 'LG004 invitation');
    RAISE NOTICE 'ok: an invitation can only be closed, once';

    PERFORM pg_temp.new_invitation(3);
    RAISE NOTICE 'ok: once one is closed, a merchant can get another';

    PERFORM pg_temp.must_refuse('an invitation deleted', 'DELETE FROM gateway.merchant_invitation WHERE invitation_id = pg_temp.id(1)', 'LG003 gateway.merchant_invitation is');
    PERFORM pg_temp.must_refuse('the invitations truncated', 'TRUNCATE gateway.merchant_invitation', 'LG003 gateway.merchant_invitation is');
    RAISE NOTICE 'ok: invitations are never deleted';
END $$;

-- What a merchant signs in with -----------------------------------------------------------------

DO $$
DECLARE
    change TEXT := 'UPDATE gateway.merchant_sign_in SET %s WHERE sign_in_id = pg_temp.id(1)';
    ending TEXT := 'ended_at = ''2026-12-23T00:00:00Z'', password_hash = NULL, authenticator_key = NULL';
    bad TEXT;
BEGIN
    PERFORM pg_temp.must_refuse('a sign-in of a merchant in the settings', $q$SELECT pg_temp.new_sign_in(9, merchant => 'settings-035')$q$, 'merchant_sign_in_client_id_fkey');
    RAISE NOTICE 'ok: a sign-in belongs to a merchant the gateway keeps';

    FOREACH bad IN ARRAY ARRAY['correct horse battery staple', '', pg_temp.a_hash('0'), pg_temp.a_hash('many'), pg_temp.a_hash() || 'h', left(pg_temp.a_hash(), -1), ' ' || pg_temp.a_hash()] LOOP
        PERFORM pg_temp.must_refuse('the password ' || bad, format('SELECT pg_temp.new_sign_in(9, password_hash => %L)', bad), 'merchant_sign_in_password_hash_check');
    END LOOP;
    RAISE NOTICE 'ok: a password is only ever stored as its hash';

    FOREACH bad IN ARRAY ARRAY[
        repeat('ABCDEFGH234567AA', 2), '', 'v1.0123abcd.' || repeat('k', 37), 'v1.0123ABCD.' || repeat('k', 80), 'v1.0123abc.' || repeat('k', 80),
        'v1x0123abcd.' || repeat('k', 80), 'v1.0123abcdx' || repeat('k', 80), 'v2.0123abcd.' || repeat('k', 80), pg_temp.a_key() || '=', ' ' || pg_temp.a_key()] LOOP
        PERFORM pg_temp.must_refuse('the authenticator key ' || bad, format('SELECT pg_temp.new_sign_in(9, authenticator_key => %L)', bad), 'merchant_sign_in_authenticator_key_check');
    END LOOP;
    RAISE NOTICE 'ok: an authenticator key is only ever stored encrypted';

    PERFORM pg_temp.must_refuse('a sign-in without a password', 'SELECT pg_temp.new_sign_in(9, password_hash => NULL)', 'ck_merchant_sign_in_secrets');
    PERFORM pg_temp.must_refuse('a sign-in without an authenticator', 'SELECT pg_temp.new_sign_in(9, authenticator_key => NULL)', 'ck_merchant_sign_in_secrets');
    PERFORM pg_temp.must_refuse('an ended sign-in with its password', 'SELECT pg_temp.new_sign_in(9, authenticator_key => NULL, ended_at => now())', 'ck_merchant_sign_in_secrets');
    PERFORM pg_temp.must_refuse('an ended sign-in with its authenticator', 'SELECT pg_temp.new_sign_in(9, password_hash => NULL, ended_at => now())', 'ck_merchant_sign_in_secrets');
    RAISE NOTICE 'ok: a sign-in has both secrets while it works and neither once it has ended';

    PERFORM pg_temp.new_sign_in(1);
    PERFORM pg_temp.new_sign_in(2, merchant => 'another-035');
    PERFORM pg_temp.must_refuse('a second sign-in', 'SELECT pg_temp.new_sign_in(3)', 'uq_merchant_sign_in_active');
    RAISE NOTICE 'ok: a merchant has one sign-in at a time';

    EXECUTE format(change, 'authenticator_key = pg_temp.a_key(''n'')');
    RAISE NOTICE 'ok: the authenticator key can be encrypted again';

    PERFORM pg_temp.must_refuse('another password in its place', format(change, 'password_hash = pg_temp.a_hash(''700000'')'), 'LG004 merchant sign-in');
    FOREACH bad IN ARRAY ARRAY['sign_in_id = pg_temp.id(9)', $q$client_id = 'another-035'$q$, $q$set_at = set_at - interval '1 day'$q$] LOOP
        PERFORM pg_temp.must_refuse('a sign-in changed: ' || bad, format(change, bad), 'LG004 merchant sign-in');
        PERFORM pg_temp.must_refuse('a sign-in changed as it ended: ' || bad, format(change, bad || ', ' || ending), 'LG004 merchant sign-in');
    END LOOP;
    PERFORM pg_temp.must_refuse('a sign-in ended with its secrets left', format(change, 'ended_at = now()'), 'ck_merchant_sign_in_secrets');
    EXECUTE format(change, ending);
    PERFORM pg_temp.must_refuse('an ended sign-in brought back', format(change, 'ended_at = NULL, password_hash = pg_temp.a_hash(), authenticator_key = pg_temp.a_key()'), 'LG004 merchant sign-in');
    PERFORM pg_temp.must_refuse('an ended sign-in ended again', format(change, 'ended_at = now()'), 'LG004 merchant sign-in');
    RAISE NOTICE 'ok: otherwise a sign-in can only end, once, which wipes both secrets';

    PERFORM pg_temp.new_sign_in(3);
    RAISE NOTICE 'ok: once one has ended, a merchant can set another';

    PERFORM pg_temp.must_refuse('a sign-in deleted', 'DELETE FROM gateway.merchant_sign_in WHERE sign_in_id = pg_temp.id(1)', 'LG003 gateway.merchant_sign_in is');
    PERFORM pg_temp.must_refuse('the sign-ins truncated', 'TRUNCATE gateway.merchant_sign_in', 'LG003 gateway.merchant_sign_in is');
    RAISE NOTICE 'ok: sign-ins are never deleted';
END $$;

-- Sign-in state, sessions and the log -----------------------------------------------------------

INSERT INTO ops.merchant_guard (client_id) VALUES ('merchant-035');
INSERT INTO ops.reviewer_guard (username) VALUES ('reviewer-035');

DO $$
DECLARE
    change TEXT := 'UPDATE ops.merchant_session SET %s WHERE session_id = pg_temp.id(1)';
    logging TEXT := 'INSERT INTO ops.merchant_access_event (client_id, kind, occurred_at, session_id) VALUES (%L, %L, now(), %s)';
    part TEXT;
BEGIN
    IF (SELECT (failed_attempts, locked_until, last_totp_step, wrong_passwords) FROM ops.merchant_guard WHERE client_id = 'merchant-035') IS DISTINCT FROM (0, NULL::TIMESTAMPTZ, 0::BIGINT, 0)
       OR (SELECT wrong_passwords FROM ops.reviewer_guard WHERE username = 'reviewer-035') <> 0 THEN
        RAISE EXCEPTION 'FAILED: sign-in state does not start at nothing';
    END IF;
    PERFORM pg_temp.must_refuse('sign-in state of a merchant in the settings', $q$INSERT INTO ops.merchant_guard (client_id) VALUES ('settings-035')$q$, 'merchant_guard_client_id_fkey');
    PERFORM pg_temp.must_refuse('fewer than no failures', 'UPDATE ops.merchant_guard SET failed_attempts = -1', 'merchant_guard_failed_attempts_check');
    PERFORM pg_temp.must_refuse('a code from before there were any', 'UPDATE ops.merchant_guard SET last_totp_step = -1', 'merchant_guard_last_totp_step_check');
    PERFORM pg_temp.must_refuse('fewer than no wrong passwords', 'UPDATE ops.merchant_guard SET wrong_passwords = -1', 'merchant_guard_wrong_passwords_check');
    PERFORM pg_temp.must_refuse('fewer than no wrong passwords of a reviewer', 'UPDATE ops.reviewer_guard SET wrong_passwords = -1', 'reviewer_guard_wrong_passwords_check');
    RAISE NOTICE 'ok: sign-in state starts at nothing, is a kept merchant''s, and never goes below nothing';

    PERFORM pg_temp.must_refuse('a session of a merchant in the settings', $q$SELECT pg_temp.new_session(9, merchant => 'settings-035')$q$, 'merchant_session_client_id_fkey');
    PERFORM pg_temp.must_refuse('a session with a short token hash', $q$SELECT pg_temp.new_session(9, token => decode(repeat('01', 31), 'hex'))$q$, 'merchant_session_token_sha256_check');
    PERFORM pg_temp.must_refuse('a session with a short fingerprint', $q$SELECT pg_temp.new_session(9, fingerprint => decode(repeat('01', 31), 'hex'))$q$, 'merchant_session_credential_fingerprint_check');
    PERFORM pg_temp.must_refuse('a session used before it began', $q$SELECT pg_temp.new_session(9, last_seen_at => '2026-12-22T08:59:59Z')$q$, 'ck_merchant_session_times');
    PERFORM pg_temp.must_refuse('a session over as it begins', $q$SELECT pg_temp.new_session(9, expires_at => '2026-12-22T09:00:00Z')$q$, 'ck_merchant_session_times');
    PERFORM pg_temp.must_refuse('a session ended before it began', $q$SELECT pg_temp.new_session(9, ended_at => '2026-12-22T08:59:59Z')$q$, 'ck_merchant_session_times');
    PERFORM pg_temp.new_session(1);
    PERFORM pg_temp.must_refuse('two sessions with one token', $q$SELECT pg_temp.new_session(9, token => decode(lpad('1', 64, '0'), 'hex'))$q$, 'merchant_session_token_sha256_key');
    RAISE NOTICE 'ok: a session is a kept merchant''s, found by the SHA-256 of its own token, with times in order';

    FOREACH part IN ARRAY ARRAY[
        'session_id = pg_temp.id(9)', $q$token_sha256 = decode(repeat('bb', 32), 'hex')$q$, $q$client_id = 'another-035'$q$, $q$credential_fingerprint = decode(repeat('bb', 32), 'hex')$q$,
        $q$created_at = created_at - interval '1 hour'$q$, $q$expires_at = expires_at + interval '1 hour'$q$] LOOP
        PERFORM pg_temp.must_refuse('a session changed: ' || part, format(change, part), 'LG005 a merchant session');
    END LOOP;
    EXECUTE format(change, $q$last_seen_at = '2026-12-22T09:10:00Z'$q$);
    PERFORM pg_temp.must_refuse('a session used earlier than it was', format(change, $q$last_seen_at = '2026-12-22T09:05:00Z'$q$), 'LG005 a merchant session');
    EXECUTE format(change, $q$ended_at = '2026-12-22T09:20:00Z'$q$);
    PERFORM pg_temp.must_refuse('an ended session opened again', format(change, 'ended_at = NULL'), 'LG005 a merchant session');
    PERFORM pg_temp.must_refuse('an ended session used', format(change, $q$last_seen_at = '2026-12-22T09:30:00Z'$q$), 'LG005 a merchant session');
    PERFORM pg_temp.must_refuse('a session deleted', 'DELETE FROM ops.merchant_session WHERE session_id = pg_temp.id(1)', 'LG003 ops.merchant_session is');
    PERFORM pg_temp.must_refuse('the sessions truncated', 'TRUNCATE ops.merchant_session CASCADE', 'LG003 ops.merchant_session is');
    RAISE NOTICE 'ok: a session can only be used, then ended once, and stays as evidence';

    PERFORM pg_temp.must_refuse('a sign-in of a merchant in the settings logged', format(logging, 'settings-035', 'SIGN_IN_FAILED', 'NULL'), 'merchant_access_event_client_id_fkey');
    PERFORM pg_temp.must_refuse('something unknown logged', format(logging, 'merchant-035', 'WRONG_PASSWORD', 'NULL'), 'merchant_access_event_kind_check');
    PERFORM pg_temp.must_refuse('a session there is none of logged', format(logging, 'merchant-035', 'SIGNED_IN', 'pg_temp.id(9)'), 'merchant_access_event_session_id_fkey');
    FOREACH part IN ARRAY ARRAY['SIGNED_IN', 'SIGNED_OUT'] LOOP
        PERFORM pg_temp.must_refuse(part || ' logged without its session', format(logging, 'merchant-035', part, 'NULL'), 'ck_merchant_access_event_session');
        EXECUTE format(logging, 'merchant-035', part, 'pg_temp.id(1)');
    END LOOP;
    FOREACH part IN ARRAY ARRAY['SIGN_IN_FAILED', 'LOCKED_OUT', 'SIGN_IN_BLOCKED'] LOOP
        PERFORM pg_temp.must_refuse(part || ' logged with a session', format(logging, 'merchant-035', part, 'pg_temp.id(1)'), 'ck_merchant_access_event_session');
        EXECUTE format(logging, 'merchant-035', part, 'NULL');
    END LOOP;
    RAISE NOTICE 'ok: the log says what happened to which merchant, and names the session of a sign-in and a sign-out';

    PERFORM pg_temp.must_refuse('the log changed', $q$UPDATE ops.merchant_access_event SET occurred_at = now()$q$, 'LG003 ops.merchant_access_event is');
    PERFORM pg_temp.must_refuse('an entry of the log deleted', $q$DELETE FROM ops.merchant_access_event WHERE client_id = 'merchant-035'$q$, 'LG003 ops.merchant_access_event is');
    PERFORM pg_temp.must_refuse('the log truncated', 'TRUNCATE ops.merchant_access_event', 'LG003 ops.merchant_access_event is');
    RAISE NOTICE 'ok: the log is append-only';
END $$;

-- The merchant's history ------------------------------------------------------------------------

DO $$
DECLARE
    acting TEXT := 'INSERT INTO gateway.merchant_action (client_id, sequence, action, actor, reason, occurred_at) VALUES (''merchant-035'', %s, %L, %L, %L, now())';
BEGIN
    PERFORM pg_temp.must_refuse('an invitation without a reason', format(acting, 1, 'INVITED', 'asha', NULL), 'ck_merchant_action_reason');
    PERFORM pg_temp.must_refuse('a sign-in removed without a reason', format(acting, 1, 'SIGN_IN_REMOVED', 'asha', ' '), 'ck_merchant_action_reason');
    PERFORM pg_temp.must_refuse('an account suspended without a reason', format(acting, 1, 'SUSPENDED', 'asha', NULL), 'ck_merchant_action_reason');
    PERFORM pg_temp.must_refuse('something unknown done', format(acting, 1, 'SIGNED_IN', 'asha', 'Because.'), 'merchant_action_action_check');
    EXECUTE format(acting, 1, 'INVITED', 'asha', 'Because.');
    EXECUTE format(acting, 2, 'SIGN_IN_SET', 'merchant-035', NULL);
    EXECUTE format(acting, 3, 'SIGN_IN_REMOVED', 'asha', 'Because.');
    EXECUTE format(acting, 4, 'KEY_CREATED', 'merchant-035', NULL);
    EXECUTE format(acting, 5, 'KEY_REVOKED', 'merchant-035', NULL);
    RAISE NOTICE 'ok: staff give a reason to invite a merchant or remove its sign-in; the merchant gives none for its own';
END $$;

ROLLBACK;
