-- Constraint tests for 034_merchants. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/034_merchant_constraints.sql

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

-- An account for the merchant n, which the gateway keeps. Everything about it can be given.
CREATE FUNCTION pg_temp.new_merchant(
    merchant TEXT,
    name TEXT DEFAULT 'Acme Books',
    status TEXT DEFAULT 'ONBOARDING',
    tier TEXT DEFAULT 'STANDARD',
    basis_points INTEGER DEFAULT NULL,
    fixed_fee NUMERIC DEFAULT NULL,
    minimum_fee NUMERIC DEFAULT NULL,
    mode TEXT DEFAULT NULL,
    cut_off TIME DEFAULT NULL,
    delay_days INTEGER DEFAULT NULL,
    row_version INTEGER DEFAULT 1) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.api_client (client_id, display_name, role, source) VALUES (merchant, merchant, 'MERCHANT', 'GATEWAY');
    INSERT INTO gateway.merchant (
        client_id, name, status, tier, fee_basis_points, fixed_fee, minimum_fee, schedule_mode, schedule_cut_off, schedule_delay_days,
        opened_at, row_version)
    VALUES (merchant, name, status, tier, basis_points, fixed_fee, minimum_fee, mode, cut_off, delay_days, '2026-12-22T00:00:00Z', row_version);
$$;

CREATE FUNCTION pg_temp.new_action(
    n INTEGER, action TEXT, reason TEXT DEFAULT 'Because.', actor TEXT DEFAULT 'asha', detail TEXT DEFAULT NULL, merchant TEXT DEFAULT 'merchant-034')
    RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.merchant_action (client_id, sequence, action, actor, reason, detail, occurred_at)
    VALUES (merchant, n, action, actor, reason, detail, '2026-12-22T00:00:00Z');
$$;

CREATE FUNCTION pg_temp.new_key(
    n INTEGER,
    hash TEXT DEFAULT NULL,
    hint TEXT DEFAULT 'x9Zk',
    label TEXT DEFAULT NULL,
    created_by TEXT DEFAULT 'merchant-034',
    revoked_at TIMESTAMPTZ DEFAULT NULL,
    revoked_by TEXT DEFAULT NULL,
    merchant TEXT DEFAULT 'merchant-034') RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.merchant_api_key (key_id, client_id, key_sha256, hint, label, created_at, created_by, revoked_at, revoked_by)
    VALUES (('d0000000-0000-0000-0000-' || lpad(n::TEXT, 12, '0'))::UUID, merchant, coalesce(hash, lpad(n::TEXT, 64, '0')), hint, label,
            '2026-12-22T00:00:00Z', created_by, revoked_at, revoked_by);
$$;

-- Who keeps a merchant --------------------------------------------------------------------------

INSERT INTO gateway.api_client (client_id, display_name, key_sha256, role) VALUES ('Settings Merchant 034', 'x', repeat('3', 64), 'MERCHANT');
INSERT INTO gateway.api_client (client_id, display_name, role, source) VALUES ('kept-034', 'x', 'MERCHANT', 'GATEWAY'), ('kept-034b', 'x', 'MERCHANT', 'GATEWAY');

DO $$
DECLARE
    bad_id TEXT;
BEGIN
    IF (SELECT source FROM gateway.api_client WHERE client_id = 'Settings Merchant 034') <> 'SETTINGS' THEN
        RAISE EXCEPTION 'FAILED: a merchant written as before is not one of the settings';
    END IF;
    UPDATE gateway.api_client SET key_sha256 = repeat('4', 64) WHERE client_id = 'Settings Merchant 034';
    RAISE NOTICE 'ok: a merchant in the settings is written as before, with any ID, and its key can be replaced';

    PERFORM pg_temp.must_refuse(
        'a merchant kept by nobody known',
        $q$INSERT INTO gateway.api_client (client_id, display_name, key_sha256, role, source) VALUES ('other-034', 'x', repeat('5', 64), 'MERCHANT', 'ELSEWHERE')$q$,
        'api_client_source_check');
    RAISE NOTICE 'ok: a merchant is kept in the settings or by the gateway';

    PERFORM pg_temp.must_refuse(
        'a merchant in the settings without a key', $q$INSERT INTO gateway.api_client (client_id, display_name, role) VALUES ('other-034', 'x', 'MERCHANT')$q$, 'ck_api_client_key');
    PERFORM pg_temp.must_refuse(
        'a key taken from a merchant in the settings', $q$UPDATE gateway.api_client SET key_sha256 = NULL WHERE client_id = 'Settings Merchant 034'$q$, 'ck_api_client_key');
    RAISE NOTICE 'ok: a merchant in the settings has its key here';

    PERFORM pg_temp.must_refuse(
        'a merchant the gateway keeps with a key of the settings',
        $q$INSERT INTO gateway.api_client (client_id, display_name, key_sha256, role, source) VALUES ('other-034', 'x', repeat('5', 64), 'MERCHANT', 'GATEWAY')$q$,
        'ck_api_client_key');
    PERFORM pg_temp.must_refuse(
        'a key of the settings given to a merchant the gateway keeps', $q$UPDATE gateway.api_client SET key_sha256 = repeat('5', 64) WHERE client_id = 'kept-034'$q$, 'ck_api_client_key');
    RAISE NOTICE 'ok: a merchant the gateway keeps has no key among the settings''';

    PERFORM pg_temp.must_refuse(
        'a reviewer kept as a merchant', $q$INSERT INTO gateway.api_client (client_id, display_name, role, source) VALUES ('other-034', 'x', 'REVIEWER', 'GATEWAY')$q$, 'ck_api_client_gateway');
    RAISE NOTICE 'ok: only a merchant can be kept by the gateway';

    FOREACH bad_id IN ARRAY ARRAY['Acme', 'ab', '1acme', '-acme', 'acme-', 'acme books', 'acme.books', '', repeat('a', 65)] LOOP
        PERFORM pg_temp.must_refuse(
            'the ID ' || bad_id, format('INSERT INTO gateway.api_client (client_id, display_name, role, source) VALUES (%L, ''x'', ''MERCHANT'', ''GATEWAY'')', bad_id), 'ck_api_client_gateway');
    END LOOP;
    INSERT INTO gateway.api_client (client_id, display_name, role, source) VALUES ('a-1', 'x', 'MERCHANT', 'GATEWAY'), (repeat('a', 64), 'x', 'MERCHANT', 'GATEWAY');
    RAISE NOTICE 'ok: the ID of a merchant the gateway keeps is lowercase words and digits joined by hyphens, 3 to 64 characters';

    PERFORM pg_temp.must_refuse(
        'a merchant moved out of the settings', $q$UPDATE gateway.api_client SET source = 'GATEWAY', key_sha256 = NULL WHERE client_id = 'Settings Merchant 034'$q$, 'LG004 merchant Settings Merchant 034: who keeps it');
    PERFORM pg_temp.must_refuse(
        'a merchant moved into the settings', $q$UPDATE gateway.api_client SET source = 'SETTINGS', key_sha256 = repeat('5', 64) WHERE client_id = 'kept-034'$q$, 'LG004 merchant kept-034: who keeps it');
    RAISE NOTICE 'ok: who keeps a merchant never changes';
END $$;

-- The account -----------------------------------------------------------------------------------

DO $$
DECLARE
    account TEXT := 'INSERT INTO gateway.merchant (client_id, source, name, status, tier, opened_at, row_version) VALUES (%L, %L, ''x'', ''ONBOARDING'', ''STANDARD'', now(), 1)';
BEGIN
    PERFORM pg_temp.must_refuse('an account for a merchant in the settings', format(account, 'Settings Merchant 034', 'GATEWAY'), 'merchant_client_id_source_fkey');
    PERFORM pg_temp.must_refuse('an account that says it is in the settings', format(account, 'Settings Merchant 034', 'SETTINGS'), 'merchant_source_check');
    PERFORM pg_temp.must_refuse('an account for nobody', format(account, 'nobody-034', 'GATEWAY'), 'merchant_client_id_source_fkey');
    RAISE NOTICE 'ok: an account belongs to a merchant the gateway keeps';

    PERFORM pg_temp.must_refuse('an account with a blank name', $q$SELECT pg_temp.new_merchant('other-034', name => ' ')$q$, 'merchant_name_check');
    PERFORM pg_temp.must_refuse('an account with a name of 101 characters', $q$SELECT pg_temp.new_merchant('other-034', name => repeat('x', 101))$q$, 'merchant_name_check');
    PERFORM pg_temp.new_merchant('long-034', name => repeat('x', 100));
    RAISE NOTICE 'ok: an account has a name of 1 to 100 characters';

    PERFORM pg_temp.must_refuse('an account that starts active', $q$SELECT pg_temp.new_merchant('other-034', status => 'ACTIVE')$q$, 'LG004 merchant other-034 must start onboarding');
    PERFORM pg_temp.must_refuse('an account that starts on the higher limits', $q$SELECT pg_temp.new_merchant('other-034', tier => 'VERIFIED')$q$, 'LG004 merchant other-034 must start onboarding');
    PERFORM pg_temp.must_refuse('an account that starts at version 2', $q$SELECT pg_temp.new_merchant('other-034', row_version => 2)$q$, 'LG004 merchant other-034 must start onboarding');
    RAISE NOTICE 'ok: an account starts onboarding, on the standard limits, at version 1';

    PERFORM pg_temp.must_refuse('a percentage below 0', $q$SELECT pg_temp.new_merchant('other-034', basis_points => -1)$q$, 'merchant_fee_basis_points_check');
    PERFORM pg_temp.must_refuse('a percentage of 100', $q$SELECT pg_temp.new_merchant('other-034', basis_points => 10000)$q$, 'merchant_fee_basis_points_check');
    PERFORM pg_temp.must_refuse('a fixed fee below 0', $q$SELECT pg_temp.new_merchant('other-034', fixed_fee => -0.01)$q$, 'merchant_fixed_fee_check');
    PERFORM pg_temp.must_refuse('a fixed fee over 10,000 rupees', $q$SELECT pg_temp.new_merchant('other-034', fixed_fee => 10000.01)$q$, 'merchant_fixed_fee_check');
    PERFORM pg_temp.must_refuse('a fixed fee of parts of a paisa', $q$SELECT pg_temp.new_merchant('other-034', fixed_fee => 1.234)$q$, 'merchant_fixed_fee_check');
    PERFORM pg_temp.must_refuse('a minimum fee below 0', $q$SELECT pg_temp.new_merchant('other-034', minimum_fee => -0.01)$q$, 'merchant_minimum_fee_check');
    PERFORM pg_temp.must_refuse('a minimum fee over 10,000 rupees', $q$SELECT pg_temp.new_merchant('other-034', minimum_fee => 10000.01)$q$, 'merchant_minimum_fee_check');
    PERFORM pg_temp.must_refuse('a minimum fee of parts of a paisa', $q$SELECT pg_temp.new_merchant('other-034', minimum_fee => 1.234)$q$, 'merchant_minimum_fee_check');
    PERFORM pg_temp.new_merchant('fees-low-034', basis_points => 0, fixed_fee => 0, minimum_fee => 0);
    PERFORM pg_temp.new_merchant('fees-high-034', basis_points => 9999, fixed_fee => 10000, minimum_fee => 9999.99);
    RAISE NOTICE 'ok: a merchant''s own fees are a percentage below 100 and up to 10,000 rupees, to the paisa';

    PERFORM pg_temp.must_refuse('a schedule of another kind', $q$SELECT pg_temp.new_merchant('other-034', mode => 'WEEKLY')$q$, 'merchant_schedule_mode_check');
    PERFORM pg_temp.must_refuse('a cut-off at 24:00', $q$SELECT pg_temp.new_merchant('other-034', cut_off => '24:00')$q$, 'merchant_schedule_cut_off_check');
    PERFORM pg_temp.must_refuse('a cut-off with seconds', $q$SELECT pg_temp.new_merchant('other-034', cut_off => '12:30:30')$q$, 'merchant_schedule_cut_off_check');
    PERFORM pg_temp.must_refuse('a delay below 0 days', $q$SELECT pg_temp.new_merchant('other-034', delay_days => -1)$q$, 'merchant_schedule_delay_days_check');
    PERFORM pg_temp.must_refuse('a delay of 31 days', $q$SELECT pg_temp.new_merchant('other-034', delay_days => 31)$q$, 'merchant_schedule_delay_days_check');
    PERFORM pg_temp.new_merchant('schedule-low-034', mode => 'IMMEDIATE', cut_off => '00:00', delay_days => 0);
    PERFORM pg_temp.new_merchant('schedule-high-034', mode => 'DAILY', cut_off => '23:59', delay_days => 30);
    RAISE NOTICE 'ok: a merchant''s own schedule is at once or daily, with a cut-off to the minute and up to 30 days';
END $$;

SELECT pg_temp.new_merchant('merchant-034');
-- Its business is verified, without which it could be neither active nor on the higher limits (038).
INSERT INTO gateway.merchant_business_check (
    check_id, client_id, status, registration, provider, reference, registered_name, name_match, findings, sent_at, since)
VALUES (gen_random_uuid(), 'merchant-034', 'APPROVED', 'XXXX0001', 'a-company', 'chk_1', 'Acme Books', 'MATCHED', '{}', now(), now());

DO $$
DECLARE
    change TEXT := 'UPDATE gateway.merchant SET %s, row_version = row_version + 1 WHERE client_id = ''merchant-034''';
BEGIN
    PERFORM pg_temp.must_refuse('a second account for one merchant', $q$INSERT INTO gateway.merchant (client_id, name, status, tier, opened_at, row_version) VALUES ('merchant-034', 'x', 'ONBOARDING', 'STANDARD', now(), 1)$q$, 'merchant_pkey');
    RAISE NOTICE 'ok: a merchant has one account';

    PERFORM pg_temp.must_refuse('an unknown tier', format(change, $q$tier = 'GOLD'$q$), 'merchant_tier_check');
    EXECUTE format(change, $q$tier = 'VERIFIED', name = 'Acme Books and Music', fee_basis_points = 150$q$);
    EXECUTE format(change, $q$tier = 'STANDARD'$q$);
    RAISE NOTICE 'ok: the name, the limits and the terms can change, and the limits are the standard or the higher ones';

    PERFORM pg_temp.must_refuse('a merchant suspended before it was active', format(change, $q$status = 'SUSPENDED'$q$), 'LG004 merchant merchant-034 cannot go from ONBOARDING to SUSPENDED');
    EXECUTE format(change, $q$status = 'ACTIVE'$q$);
    PERFORM pg_temp.must_refuse('an active merchant put back to onboarding', format(change, $q$status = 'ONBOARDING'$q$), 'LG004 merchant merchant-034 cannot go from ACTIVE to ONBOARDING');
    -- An unknown status is no step the guard knows; with the guard set aside, the list of statuses refuses it by itself.
    PERFORM pg_temp.must_refuse('an unknown status', format(change, $q$status = 'CLOSED'$q$), 'LG004 merchant merchant-034 cannot go from ACTIVE to CLOSED');
    ALTER TABLE gateway.merchant DISABLE TRIGGER merchant_guard;
    PERFORM pg_temp.must_refuse('an unknown status', format(change, $q$status = 'CLOSED'$q$), 'merchant_status_check');
    ALTER TABLE gateway.merchant ENABLE TRIGGER merchant_guard;
    EXECUTE format(change, $q$status = 'SUSPENDED'$q$);
    PERFORM pg_temp.must_refuse('a suspended merchant put back to onboarding', format(change, $q$status = 'ONBOARDING'$q$), 'LG004 merchant merchant-034 cannot go from SUSPENDED to ONBOARDING');
    EXECUTE format(change, $q$status = 'ACTIVE'$q$);
    RAISE NOTICE 'ok: a merchant is activated once, then only suspended and resumed';

    PERFORM pg_temp.must_refuse('another ID for a merchant', format(change, $q$client_id = 'kept-034'$q$), 'LG004 merchant merchant-034: its ID');
    PERFORM pg_temp.must_refuse('another opening time', format(change, $q$opened_at = opened_at - interval '1 day'$q$), 'LG004 merchant merchant-034: its ID and when');
    RAISE NOTICE 'ok: a merchant''s ID and opening time never change';

    PERFORM pg_temp.must_refuse('a change that leaves the version', $q$UPDATE gateway.merchant SET name = 'y' WHERE client_id = 'merchant-034'$q$, 'LG004 merchant merchant-034: every change');
    PERFORM pg_temp.must_refuse('a change that skips a version', $q$UPDATE gateway.merchant SET name = 'y', row_version = row_version + 2 WHERE client_id = 'merchant-034'$q$, 'LG004 merchant merchant-034: every change');
    RAISE NOTICE 'ok: every change moves the version by one';

    PERFORM pg_temp.must_refuse('an account deleted', $q$DELETE FROM gateway.merchant WHERE client_id = 'merchant-034'$q$, 'LG003 gateway.merchant is');
    PERFORM pg_temp.must_refuse('the accounts truncated', 'TRUNCATE gateway.merchant CASCADE', 'LG003 gateway.merchant is');
    RAISE NOTICE 'ok: accounts are never deleted';
END $$;

-- The history -----------------------------------------------------------------------------------

DO $$
DECLARE
    kind TEXT;
    n INTEGER := 0;
BEGIN
    FOREACH kind IN ARRAY ARRAY['OPENED', 'ACTIVATED', 'SUSPENDED', 'RESUMED', 'RENAMED', 'TIER_CHANGED', 'TERMS_CHANGED'] LOOP
        n := n + 1;
        PERFORM pg_temp.must_refuse(kind || ' without a reason', format('SELECT pg_temp.new_action(%s, %L, reason => NULL)', n, kind), 'ck_merchant_action_reason');
        PERFORM pg_temp.must_refuse(kind || ' with a blank reason', format('SELECT pg_temp.new_action(%s, %L, reason => '' '')', n, kind), 'ck_merchant_action_reason');
        PERFORM pg_temp.new_action(n, kind);
    END LOOP;
    PERFORM pg_temp.new_action(8, 'KEY_CREATED', reason => NULL, actor => 'merchant-034');
    PERFORM pg_temp.new_action(9, 'KEY_REVOKED', reason => NULL, actor => 'merchant-034', detail => repeat('d', 1000));
    PERFORM pg_temp.new_action(10, 'KEY_REVOKED', reason => repeat('r', 2000));
    RAISE NOTICE 'ok: every change by staff says why; a merchant''s change to its own keys need not';

    PERFORM pg_temp.must_refuse('an unknown action', $q$SELECT pg_temp.new_action(11, 'CLOSED')$q$, 'merchant_action_action_check');
    PERFORM pg_temp.must_refuse('an action by nobody', $q$SELECT pg_temp.new_action(11, 'RENAMED', actor => ' ')$q$, 'merchant_action_actor_check');
    PERFORM pg_temp.must_refuse('a reason over 2,000 characters', $q$SELECT pg_temp.new_action(11, 'RENAMED', reason => repeat('r', 2001))$q$, 'merchant_action_reason_check');
    PERFORM pg_temp.must_refuse('a detail over 1,000 characters', $q$SELECT pg_temp.new_action(11, 'RENAMED', detail => repeat('d', 1001))$q$, 'merchant_action_detail_check');
    PERFORM pg_temp.must_refuse('an action numbered 0', $q$SELECT pg_temp.new_action(0, 'RENAMED')$q$, 'merchant_action_sequence_check');
    PERFORM pg_temp.must_refuse('two actions with one number', $q$SELECT pg_temp.new_action(10, 'RENAMED')$q$, 'merchant_action_pkey');
    PERFORM pg_temp.must_refuse('an action on a merchant without an account', $q$SELECT pg_temp.new_action(1, 'RENAMED', merchant => 'kept-034')$q$, 'merchant_action_client_id_fkey');
    RAISE NOTICE 'ok: an action is a known one, by somebody, on an account, in order';

    PERFORM pg_temp.must_refuse('the history rewritten', $q$UPDATE gateway.merchant_action SET reason = 'Another.' WHERE client_id = 'merchant-034' AND sequence = 1$q$, 'LG003 gateway.merchant_action is');
    PERFORM pg_temp.must_refuse('the history deleted', $q$DELETE FROM gateway.merchant_action WHERE client_id = 'merchant-034' AND sequence = 1$q$, 'LG003 gateway.merchant_action is');
    PERFORM pg_temp.must_refuse('the history truncated', 'TRUNCATE gateway.merchant_action', 'LG003 gateway.merchant_action is');
    RAISE NOTICE 'ok: a merchant''s history is only added to';
END $$;

-- API keys --------------------------------------------------------------------------------------

DO $$
DECLARE
    change TEXT := 'UPDATE gateway.merchant_api_key SET %s WHERE key_id = ''d0000000-0000-0000-0000-000000000001''';
    other_column TEXT;
BEGIN
    PERFORM pg_temp.must_refuse('a key kept as itself', $q$SELECT pg_temp.new_key(1, hash => 'gwk_test_the-key-itself')$q$, 'merchant_api_key_key_sha256_check');
    PERFORM pg_temp.must_refuse('a hash in capitals', $q$SELECT pg_temp.new_key(1, hash => repeat('A', 64))$q$, 'merchant_api_key_key_sha256_check');
    PERFORM pg_temp.must_refuse('a hint of five characters', $q$SELECT pg_temp.new_key(1, hint => '12345')$q$, 'merchant_api_key_hint_check');
    PERFORM pg_temp.must_refuse('a hint of three characters', $q$SELECT pg_temp.new_key(1, hint => '123')$q$, 'merchant_api_key_hint_check');
    RAISE NOTICE 'ok: only the hash of a key and its last four characters are kept';

    PERFORM pg_temp.must_refuse('a blank label', $q$SELECT pg_temp.new_key(1, label => ' ')$q$, 'merchant_api_key_label_check');
    PERFORM pg_temp.must_refuse('a label over 100 characters', $q$SELECT pg_temp.new_key(1, label => repeat('l', 101))$q$, 'merchant_api_key_label_check');
    PERFORM pg_temp.must_refuse('a key made by nobody', $q$SELECT pg_temp.new_key(1, created_by => ' ')$q$, 'merchant_api_key_created_by_check');
    PERFORM pg_temp.must_refuse('a key revoked by nobody', $q$SELECT pg_temp.new_key(1, revoked_at => now())$q$, 'ck_merchant_api_key_revoked');
    PERFORM pg_temp.must_refuse('a key revoked at no time', $q$SELECT pg_temp.new_key(1, revoked_by => 'asha')$q$, 'ck_merchant_api_key_revoked');
    PERFORM pg_temp.must_refuse('a key revoked by a blank name', $q$SELECT pg_temp.new_key(1, revoked_at => now(), revoked_by => ' ')$q$, 'merchant_api_key_revoked_by_check');
    PERFORM pg_temp.must_refuse('a key for a merchant without an account', $q$SELECT pg_temp.new_key(1, merchant => 'kept-034')$q$, 'merchant_api_key_client_id_fkey');
    PERFORM pg_temp.new_key(1, label => repeat('l', 100));
    PERFORM pg_temp.new_key(2);
    RAISE NOTICE 'ok: a key belongs to an account and says who made it and, once revoked, who did that and when';

    PERFORM pg_temp.must_refuse('one key for two merchants', $q$SELECT pg_temp.new_key(3, hash => lpad('1', 64, '0'), merchant => 'long-034')$q$, 'merchant_api_key_key_sha256_key');
    PERFORM pg_temp.must_refuse('two keys with one ID', $q$SELECT pg_temp.new_key(1, hash => repeat('9', 64))$q$, 'merchant_api_key_pkey');
    RAISE NOTICE 'ok: a key belongs to one merchant';

    PERFORM pg_temp.must_refuse(
        'a key numbered by hand',
        $q$INSERT INTO gateway.merchant_api_key (key_id, key_number, client_id, key_sha256, hint, created_at, created_by)
           VALUES ('d0000000-0000-0000-0000-000000000099', 1, 'merchant-034', repeat('8', 64), 'x9Zk', '2026-12-22T00:00:00Z', 'merchant-034')$q$,
        '428C9 cannot insert a non-DEFAULT value into column "key_number"');
    RAISE NOTICE 'ok: keys are numbered in the order they are made';

    FOREACH other_column IN ARRAY ARRAY[
        'key_id = gen_random_uuid()', 'key_number = DEFAULT', 'client_id = ''long-034''', 'key_sha256 = repeat(''9'', 64)', 'hint = ''9999''',
        'label = NULL', 'label = ''Another''', 'created_at = created_at - interval ''1 day''', 'created_by = ''asha'''] LOOP
        PERFORM pg_temp.must_refuse('a key changed: ' || other_column, format(change, other_column), 'LG004 API key d0000000-0000-0000-0000-000000000001: only its last use');
    END LOOP;
    RAISE NOTICE 'ok: nothing about a key changes but its last use and its revocation';

    EXECUTE format(change, $q$last_used_at = '2026-12-22T01:00:00Z'$q$);
    EXECUTE format(change, $q$last_used_at = '2026-12-22T02:00:00Z'$q$);
    PERFORM pg_temp.must_refuse('a last use moved back', format(change, $q$last_used_at = '2026-12-22T01:59:59Z'$q$), 'LG004 API key d0000000-0000-0000-0000-000000000001: its last use');
    PERFORM pg_temp.must_refuse('a last use forgotten', format(change, 'last_used_at = NULL'), 'LG004 API key d0000000-0000-0000-0000-000000000001: its last use');
    RAISE NOTICE 'ok: when a key was last used only moves on';

    EXECUTE format(change, $q$revoked_at = '2026-12-22T03:00:00Z', revoked_by = 'asha'$q$);
    PERFORM pg_temp.must_refuse('a revoked key brought back', format(change, 'revoked_at = NULL, revoked_by = NULL'), 'LG004 API key d0000000-0000-0000-0000-000000000001 is revoked');
    PERFORM pg_temp.must_refuse('a revoked key revoked by someone else', format(change, $q$revoked_by = 'ravi'$q$), 'LG004 API key d0000000-0000-0000-0000-000000000001 is revoked');
    PERFORM pg_temp.must_refuse('a revoked key used', format(change, $q$last_used_at = '2026-12-22T04:00:00Z'$q$), 'LG004 API key d0000000-0000-0000-0000-000000000001 is revoked');
    RAISE NOTICE 'ok: a revoked key stays revoked';

    PERFORM pg_temp.must_refuse('a key deleted', $q$DELETE FROM gateway.merchant_api_key WHERE key_id = 'd0000000-0000-0000-0000-000000000002'$q$, 'LG003 gateway.merchant_api_key is');
    PERFORM pg_temp.must_refuse('the keys truncated', 'TRUNCATE gateway.merchant_api_key', 'LG003 gateway.merchant_api_key is');
    RAISE NOTICE 'ok: keys are never deleted';
END $$;

ROLLBACK;
