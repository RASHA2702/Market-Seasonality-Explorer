-- Constraint tests for 037_merchant_business. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/037_merchant_business_constraints.sql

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

-- The ID of the business check n.
CREATE FUNCTION pg_temp.id(n INTEGER) RETURNS UUID LANGUAGE sql AS $$ SELECT ('e0000000-0000-0000-0000-' || lpad(n::TEXT, 12, '0'))::UUID $$;

CREATE FUNCTION pg_temp.new_check(
    n INTEGER,
    merchant TEXT DEFAULT 'merchant-037',
    status TEXT DEFAULT 'UNDER_REVIEW',
    registration TEXT DEFAULT 'XXXX0001',
    provider TEXT DEFAULT 'a-company',
    reference TEXT DEFAULT 'chk_1',
    registered_name TEXT DEFAULT 'Acme Books',
    name_match TEXT DEFAULT 'MATCHED',
    findings TEXT[] DEFAULT '{}',
    sent_at TIMESTAMPTZ DEFAULT '2026-12-23T00:00:00Z',
    since TIMESTAMPTZ DEFAULT '2026-12-23T00:00:00Z') RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.merchant_business_check (
        check_id, client_id, status, registration, provider, reference, registered_name, name_match, findings, sent_at, since)
    VALUES (pg_temp.id(n), merchant, status, registration, provider, reference, registered_name, name_match, findings, sent_at, since);
$$;

-- Moves the business check n on.
CREATE FUNCTION pg_temp.move(n INTEGER, status TEXT) RETURNS TEXT LANGUAGE sql AS $$
    SELECT format('UPDATE gateway.merchant_business_check SET status = %L, since = ''2026-12-24T00:00:00Z'' WHERE check_id = pg_temp.id(%s)', status, n);
$$;

INSERT INTO gateway.api_client (client_id, display_name, key_sha256, role) VALUES ('settings-037', 'x', repeat('7', 64), 'MERCHANT');
INSERT INTO gateway.api_client (client_id, display_name, role, source)
SELECT client_id, 'x', 'MERCHANT', 'GATEWAY' FROM unnest(ARRAY['merchant-037', 'another-037', 'taken-back-037']) AS client_id;
INSERT INTO gateway.merchant (client_id, name, status, tier, opened_at, row_version)
SELECT client_id, 'Acme Books', 'ONBOARDING', 'STANDARD', '2026-12-23T00:00:00Z', 1
  FROM unnest(ARRAY['merchant-037', 'another-037', 'taken-back-037']) AS client_id;

-- What is kept of a business ---------------------------------------------------------------------

DO $$
DECLARE
    bad TEXT;
BEGIN
    PERFORM pg_temp.must_refuse('a business of a merchant in the settings', $q$SELECT pg_temp.new_check(9, merchant => 'settings-037')$q$, 'merchant_business_check_client_id_fkey');
    RAISE NOTICE 'ok: a business belongs to a merchant the gateway keeps';

    FOREACH bad IN ARRAY ARRAY['TESTBIZ0001', '0001', 'XXXX001', 'XXXX00012', 'xxxx0001', 'XXXX000a', 'XXXX 001', E'XXXX0001\n', 'AXXXX0001', ''] LOOP
        PERFORM pg_temp.must_refuse('the number ' || bad, format('SELECT pg_temp.new_check(9, registration => %L)', bad), 'merchant_business_check_registration_check');
    END LOOP;
    RAISE NOTICE 'ok: a number is only ever stored masked, with its last four characters';

    FOREACH bad IN ARRAY ARRAY['', '  ', repeat('a', 65)] LOOP
        PERFORM pg_temp.must_refuse('the provider ' || bad, format('SELECT pg_temp.new_check(9, provider => %L)', bad), 'merchant_business_check_provider_check');
    END LOOP;
    FOREACH bad IN ARRAY ARRAY['', '  ', repeat('a', 129)] LOOP
        PERFORM pg_temp.must_refuse('the reference ' || bad, format('SELECT pg_temp.new_check(9, reference => %L)', bad), 'merchant_business_check_reference_check');
    END LOOP;
    RAISE NOTICE 'ok: a check says who made it and under which reference';

    FOREACH bad IN ARRAY ARRAY['', '  ', repeat('a', 201)] LOOP
        PERFORM pg_temp.must_refuse('the name ' || bad, format('SELECT pg_temp.new_check(9, registered_name => %L)', bad), 'merchant_business_check_registered_name_check');
    END LOOP;
    PERFORM pg_temp.must_refuse('an unknown comparison', $q$SELECT pg_temp.new_check(9, name_match => 'NEARLY')$q$, 'merchant_business_check_name_match_check');
    RAISE NOTICE 'ok: a check has the name the business is registered under, and how it compares';

    PERFORM pg_temp.must_refuse('an unknown finding', $q$SELECT pg_temp.new_check(9, findings => ARRAY['OWNER_IN_PUBLIC_OFFICE', 'BAD_REVIEWS'])$q$, 'merchant_business_check_findings_check');
    PERFORM pg_temp.must_refuse('a finding that is nothing', 'SELECT pg_temp.new_check(9, findings => ARRAY[NULL]::TEXT[])', 'merchant_business_check_findings_check');
    RAISE NOTICE 'ok: what was found is from the known list';

    FOREACH bad IN ARRAY ARRAY['registration', 'provider', 'reference', 'registered_name', 'name_match', 'findings', 'sent_at', 'since'] LOOP
        PERFORM pg_temp.must_refuse(bad || ' left out', format('SELECT pg_temp.new_check(9, %s => NULL)', bad), format('null value in column "%s"', bad));
    END LOOP;
    PERFORM pg_temp.must_refuse('the merchant left out', 'SELECT pg_temp.new_check(9, merchant => NULL)', 'null value in column "client_id"');
    RAISE NOTICE 'ok: nothing about a check can be left out';

    PERFORM pg_temp.must_refuse('a decision before the check', $q$SELECT pg_temp.new_check(9, since => '2026-12-22T23:59:59Z')$q$, 'ck_merchant_business_check_times');
    PERFORM pg_temp.must_refuse('an unknown status', $q$SELECT pg_temp.new_check(9, status => 'LOST')$q$, 'LG004 business check');
    RAISE NOTICE 'ok: a check stands where it does since it was sent, or later';
END $$;

-- Who decides ------------------------------------------------------------------------------------

DO $$
DECLARE
    bad TEXT;
BEGIN
    PERFORM pg_temp.must_refuse('approved at once under a similar name', $q$SELECT pg_temp.new_check(9, status => 'APPROVED', name_match => 'SIMILAR')$q$, 'LG004 business check');
    PERFORM pg_temp.must_refuse('approved at once under another name', $q$SELECT pg_temp.new_check(9, status => 'APPROVED', name_match => 'DIFFERENT')$q$, 'LG004 business check');
    PERFORM pg_temp.must_refuse('approved at once with a finding', $q$SELECT pg_temp.new_check(9, status => 'APPROVED', findings => ARRAY['ADDRESS_NOT_CONFIRMED'])$q$, 'LG004 business check');
    PERFORM pg_temp.must_refuse('rejected at once', $q$SELECT pg_temp.new_check(9, status => 'REJECTED')$q$, 'LG004 business check');
    PERFORM pg_temp.must_refuse('taken back at once', $q$SELECT pg_temp.new_check(9, status => 'REVOKED')$q$, 'LG004 business check');
    PERFORM pg_temp.new_check(
        1, provider => repeat('a', 64), reference => repeat('a', 128), registered_name => repeat('a', 200), name_match => 'DIFFERENT',
        findings => ARRAY['OWNER_IN_PUBLIC_OFFICE', 'ADDRESS_NOT_CONFIRMED']);
    PERFORM pg_temp.new_check(2, merchant => 'another-037', status => 'APPROVED');
    RAISE NOTICE 'ok: a business is approved at once only in the merchant''s own name with nothing found; any other waits for a reviewer';

    PERFORM pg_temp.must_refuse('the ID of another merchant''s check', $q$SELECT pg_temp.new_check(1, merchant => 'taken-back-037')$q$, 'merchant_business_check_pkey');
    PERFORM pg_temp.must_refuse('a second one while the first waits', 'SELECT pg_temp.new_check(9)', 'uq_merchant_business_check_open');
    PERFORM pg_temp.must_refuse('a second one once one is approved', $q$SELECT pg_temp.new_check(9, merchant => 'another-037')$q$, 'uq_merchant_business_check_open');
    RAISE NOTICE 'ok: a merchant has one business that is waiting or approved at a time';

    FOREACH bad IN ARRAY ARRAY[
        'check_id = pg_temp.id(9)', $q$client_id = 'taken-back-037'$q$, $q$registration = 'XXXX0002'$q$, $q$provider = 'another'$q$, $q$reference = 'chk_2'$q$,
        $q$registered_name = 'Globex Tea'$q$, $q$name_match = 'MATCHED'$q$, $q$findings = '{}'$q$, $q$sent_at = sent_at - interval '1 day'$q$] LOOP
        PERFORM pg_temp.must_refuse('a check edited: ' || bad, format('UPDATE gateway.merchant_business_check SET %s WHERE check_id = pg_temp.id(1)', bad), 'LG004 business check');
        PERFORM pg_temp.must_refuse(
            'a check edited as it is decided: ' || bad, format('UPDATE gateway.merchant_business_check SET status = ''REJECTED'', %s WHERE check_id = pg_temp.id(1)', bad), 'LG004 business check');
    END LOOP;
    PERFORM pg_temp.must_refuse('only the time changed', $q$UPDATE gateway.merchant_business_check SET since = '2026-12-25T00:00:00Z' WHERE check_id = pg_temp.id(1)$q$, 'LG004 business check');
    RAISE NOTICE 'ok: what was found is never edited';

    PERFORM pg_temp.must_refuse('one taken back while it waits', pg_temp.move(1, 'REVOKED'), 'LG004 business check');
    EXECUTE pg_temp.move(1, 'REJECTED');
    FOREACH bad IN ARRAY ARRAY['UNDER_REVIEW', 'APPROVED', 'REVOKED'] LOOP
        PERFORM pg_temp.must_refuse('a rejected one made ' || bad, pg_temp.move(1, bad), 'LG004 business check');
    END LOOP;
    PERFORM pg_temp.new_check(3, name_match => 'SIMILAR');
    EXECUTE pg_temp.move(3, 'APPROVED');
    FOREACH bad IN ARRAY ARRAY['UNDER_REVIEW', 'REJECTED'] LOOP
        PERFORM pg_temp.must_refuse('an approved one made ' || bad, pg_temp.move(3, bad), 'LG004 business check');
    END LOOP;
    RAISE NOTICE 'ok: a reviewer decides once, and after a refusal the merchant can send another';

    PERFORM pg_temp.new_check(4, merchant => 'taken-back-037', findings => ARRAY['ON_SANCTIONS_LIST']);
    PERFORM pg_temp.must_refuse('one on a sanctions list approved', pg_temp.move(4, 'APPROVED'), 'ck_merchant_business_check_not_blocked');
    EXECUTE pg_temp.move(4, 'REJECTED');
    RAISE NOTICE 'ok: a business on a sanctions list can only be refused';
END $$;

-- An approval taken back -------------------------------------------------------------------------

DO $$
DECLARE
    merchant TEXT := 'UPDATE gateway.merchant SET %s, row_version = row_version + 1 WHERE client_id = ''taken-back-037''';
BEGIN
    PERFORM pg_temp.new_check(5, merchant => 'taken-back-037', status => 'APPROVED');
    EXECUTE format(merchant, 'status = ''ACTIVE'', tier = ''VERIFIED''');
    PERFORM pg_temp.must_refuse('taken back while the merchant is active on the higher limits', pg_temp.move(5, 'REVOKED'), 'LG004 business check');
    EXECUTE format(merchant, 'tier = ''STANDARD''');
    PERFORM pg_temp.must_refuse('taken back while the merchant is active', pg_temp.move(5, 'REVOKED'), 'LG004 business check');
    EXECUTE format(merchant, 'status = ''SUSPENDED'', tier = ''VERIFIED''');
    PERFORM pg_temp.must_refuse('taken back while the merchant is on the higher limits', pg_temp.move(5, 'REVOKED'), 'LG004 business check');
    EXECUTE format(merchant, 'tier = ''STANDARD''');
    EXECUTE pg_temp.move(5, 'REVOKED');
    EXECUTE pg_temp.move(2, 'REVOKED'); -- of another-037, which was never activated
    PERFORM pg_temp.must_refuse('one taken back approved again', pg_temp.move(5, 'APPROVED'), 'LG004 business check');
    PERFORM pg_temp.new_check(6, merchant => 'taken-back-037');
    RAISE NOTICE 'ok: an approval is taken back only from a merchant that is not active and is on the standard limits';

    PERFORM pg_temp.must_refuse('a check deleted', 'DELETE FROM gateway.merchant_business_check WHERE check_id = pg_temp.id(1)', 'LG003 gateway.merchant_business_check is');
    PERFORM pg_temp.must_refuse('the checks truncated', 'TRUNCATE gateway.merchant_business_check', 'LG003 gateway.merchant_business_check is');
    RAISE NOTICE 'ok: checks are never deleted';

    IF (SELECT array_agg(status ORDER BY check_number) FROM gateway.merchant_business_check WHERE client_id = 'taken-back-037') <> ARRAY['REJECTED', 'REVOKED', 'UNDER_REVIEW'] THEN
        RAISE EXCEPTION 'FAILED: checks are not numbered in the order they were sent';
    END IF;
    PERFORM pg_temp.must_refuse('a number given by hand', 'UPDATE gateway.merchant_business_check SET check_number = 1 WHERE check_id = pg_temp.id(6)', 'check_number');
    RAISE NOTICE 'ok: checks are numbered in the order they were sent';
END $$;

-- The merchant's history ------------------------------------------------------------------------

DO $$
DECLARE
    acting TEXT := 'INSERT INTO gateway.merchant_action (client_id, sequence, action, actor, reason, occurred_at) VALUES (''merchant-037'', %s, %L, %L, %L, now())';
    n INTEGER := 0;
    kind TEXT;
BEGIN
    FOREACH kind IN ARRAY ARRAY[
        'KEY_CREATED', 'KEY_REVOKED', 'SIGN_IN_SET', 'WEBHOOK_SET', 'WEBHOOK_SECRET_REPLACED', 'WEBHOOK_REMOVED', 'RETURN_URL_SET', 'RETURN_URL_REMOVED',
        'BUSINESS_SENT', 'BUSINESS_NOT_FOUND'] LOOP
        n := n + 1;
        PERFORM pg_temp.must_refuse(kind || ' by staff without a reason', format(acting, n, kind, 'asha', NULL), 'ck_merchant_action_reason');
        PERFORM pg_temp.must_refuse(kind || ' by staff with a blank reason', format(acting, n, kind, 'asha', ' '), 'ck_merchant_action_reason');
        EXECUTE format(acting, n, kind, 'merchant-037', NULL);
    END LOOP;
    RAISE NOTICE 'ok: a merchant gives no reason for the business it sends, nor for what it does itself otherwise';

    FOREACH kind IN ARRAY ARRAY[
        'OPENED', 'ACTIVATED', 'SUSPENDED', 'RESUMED', 'RENAMED', 'TIER_CHANGED', 'TERMS_CHANGED', 'INVITED', 'SIGN_IN_REMOVED',
        'BUSINESS_APPROVED', 'BUSINESS_REJECTED', 'BUSINESS_APPROVAL_REVOKED'] LOOP
        n := n + 1;
        PERFORM pg_temp.must_refuse(kind || ' without a reason', format(acting, n, kind, 'merchant-037', NULL), 'ck_merchant_action_reason');
        EXECUTE format(acting, n, kind, 'asha', 'Because.');
    END LOOP;
    RAISE NOTICE 'ok: a decision about a business always has a reason, like everything else only staff do';

    PERFORM pg_temp.must_refuse('something unknown done', format(acting, n + 1, 'BUSINESS_SOLD', 'asha', 'Because.'), 'merchant_action_action_check');
    RAISE NOTICE 'ok: an action is a known one';
END $$;

ROLLBACK;
