-- Constraint tests for 036_merchant_settings. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/036_merchant_settings_constraints.sql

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

-- The ID of the webhook n.
CREATE FUNCTION pg_temp.id(n INTEGER) RETURNS UUID LANGUAGE sql AS $$ SELECT ('d0000000-0000-0000-0000-' || lpad(n::TEXT, 12, '0'))::UUID $$;

-- A text with the form of an encrypted secret. It stands for nothing.
CREATE FUNCTION pg_temp.a_secret(which TEXT DEFAULT 'k') RETURNS TEXT LANGUAGE sql AS $$ SELECT 'v1.0123abcd.' || repeat(which, 80) $$;

CREATE FUNCTION pg_temp.new_webhook(
    n INTEGER,
    merchant TEXT DEFAULT 'merchant-036',
    url TEXT DEFAULT 'https://shop.example.com/hooks',
    secret TEXT DEFAULT pg_temp.a_secret(),
    secret_set_at TIMESTAMPTZ DEFAULT '2026-12-22T00:00:00Z',
    ended_at TIMESTAMPTZ DEFAULT NULL) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.merchant_webhook (webhook_id, client_id, url, secret, set_at, secret_set_at, ended_at)
    VALUES (pg_temp.id(n), merchant, url, secret, '2026-12-22T00:00:00Z', secret_set_at, ended_at);
$$;

INSERT INTO gateway.api_client (client_id, display_name, key_sha256, role) VALUES ('settings-036', 'x', repeat('6', 64), 'MERCHANT');
INSERT INTO gateway.api_client (client_id, display_name, role, source)
VALUES ('merchant-036', 'x', 'MERCHANT', 'GATEWAY'), ('another-036', 'x', 'MERCHANT', 'GATEWAY');
INSERT INTO gateway.merchant (client_id, name, status, tier, opened_at, row_version)
VALUES ('merchant-036', 'Acme Books', 'ONBOARDING', 'STANDARD', '2026-12-22T00:00:00Z', 1),
       ('another-036', 'Globex Tea', 'ONBOARDING', 'STANDARD', '2026-12-22T00:00:00Z', 1);

-- Where notifications go ------------------------------------------------------------------------

DO $$
DECLARE
    change TEXT := 'UPDATE gateway.merchant_webhook SET %s WHERE webhook_id = pg_temp.id(1)';
    ending TEXT := 'ended_at = ''2026-12-23T00:00:00Z'', url = NULL, secret = NULL';
    bad TEXT;
BEGIN
    PERFORM pg_temp.must_refuse('a webhook of a merchant in the settings', $q$SELECT pg_temp.new_webhook(9, merchant => 'settings-036')$q$, 'merchant_webhook_client_id_fkey');
    RAISE NOTICE 'ok: a webhook belongs to a merchant the gateway keeps';

    FOREACH bad IN ARRAY ARRAY[
        '', 'shop.example.com/hooks', 'ftp://shop.example.com', 'https://', ' https://shop.example.com', 'https://shop.example.com/a b', E'https://shop.example.com/\n',
        U&'https://\0455hop.example.com/', 'https://shop.example.com/' || repeat('a', 976)] LOOP
        PERFORM pg_temp.must_refuse('the URL ' || bad, format('SELECT pg_temp.new_webhook(9, url => %L)', bad), 'merchant_webhook_url_check');
    END LOOP;
    RAISE NOTICE 'ok: a URL is a whole one, in plain ASCII, of at most 1,000 characters';

    FOREACH bad IN ARRAY ARRAY[
        'gws_' || 'test_' || repeat('k', 43), '', 'v1.0123abcd.' || repeat('k', 37), 'v1.0123ABCD.' || repeat('k', 80), 'v1.0123abc.' || repeat('k', 80),
        'v1x0123abcd.' || repeat('k', 80), 'v1.0123abcdx' || repeat('k', 80), 'v2.0123abcd.' || repeat('k', 80), pg_temp.a_secret() || '=', ' ' || pg_temp.a_secret()] LOOP
        PERFORM pg_temp.must_refuse('the secret ' || bad, format('SELECT pg_temp.new_webhook(9, secret => %L)', bad), 'merchant_webhook_secret_check');
    END LOOP;
    RAISE NOTICE 'ok: a secret is only ever stored encrypted';

    PERFORM pg_temp.must_refuse('a webhook without a URL', 'SELECT pg_temp.new_webhook(9, url => NULL)', 'ck_merchant_webhook_contents');
    PERFORM pg_temp.must_refuse('a webhook without a secret', 'SELECT pg_temp.new_webhook(9, secret => NULL)', 'ck_merchant_webhook_contents');
    PERFORM pg_temp.must_refuse('an ended webhook with its URL', 'SELECT pg_temp.new_webhook(9, secret => NULL, ended_at => now())', 'ck_merchant_webhook_contents');
    PERFORM pg_temp.must_refuse('an ended webhook with its secret', 'SELECT pg_temp.new_webhook(9, url => NULL, ended_at => now())', 'ck_merchant_webhook_contents');
    RAISE NOTICE 'ok: a webhook has a URL and a secret while it is in force and neither once it has ended';

    PERFORM pg_temp.must_refuse('a secret made after it was set', $q$SELECT pg_temp.new_webhook(9, secret_set_at => '2026-12-22T00:00:01Z')$q$, 'ck_merchant_webhook_times');
    RAISE NOTICE 'ok: a secret is as old as the webhook, or older';

    PERFORM pg_temp.new_webhook(1, url => 'https://shop.example.com/' || repeat('a', 975));
    PERFORM pg_temp.new_webhook(2, merchant => 'another-036', url => 'http://localhost:9000/hooks', secret_set_at => '2026-12-21T00:00:00Z');
    PERFORM pg_temp.must_refuse('a second webhook', 'SELECT pg_temp.new_webhook(3)', 'uq_merchant_webhook_active');
    RAISE NOTICE 'ok: a merchant has one webhook at a time';

    EXECUTE format(change, 'secret = pg_temp.a_secret(''n'')');
    RAISE NOTICE 'ok: a secret can be encrypted again';

    PERFORM pg_temp.must_refuse('another URL in its place', format(change, $q$url = 'https://elsewhere.example.com/'$q$), 'LG004 merchant webhook');
    FOREACH bad IN ARRAY ARRAY[
        'webhook_id = pg_temp.id(9)', $q$client_id = 'another-036'$q$, $q$set_at = set_at + interval '1 day'$q$, $q$secret_set_at = secret_set_at - interval '1 day'$q$] LOOP
        PERFORM pg_temp.must_refuse('a webhook changed: ' || bad, format(change, bad), 'LG004 merchant webhook');
        PERFORM pg_temp.must_refuse('a webhook changed as it ended: ' || bad, format(change, bad || ', ' || ending), 'LG004 merchant webhook');
    END LOOP;
    PERFORM pg_temp.must_refuse('a webhook ended with its URL and secret left', format(change, 'ended_at = now()'), 'ck_merchant_webhook_contents');
    EXECUTE format(change, ending);
    PERFORM pg_temp.must_refuse('an ended webhook brought back', format(change, $q$ended_at = NULL, url = 'https://shop.example.com/hooks', secret = pg_temp.a_secret()$q$), 'LG004 merchant webhook');
    PERFORM pg_temp.must_refuse('an ended webhook ended again', format(change, 'ended_at = now()'), 'LG004 merchant webhook');
    RAISE NOTICE 'ok: otherwise a webhook can only end, once, which wipes its URL and its secret';

    PERFORM pg_temp.new_webhook(3);
    RAISE NOTICE 'ok: once one has ended, a merchant can set another';

    PERFORM pg_temp.must_refuse('a webhook deleted', 'DELETE FROM gateway.merchant_webhook WHERE webhook_id = pg_temp.id(1)', 'LG003 gateway.merchant_webhook is');
    PERFORM pg_temp.must_refuse('the webhooks truncated', 'TRUNCATE gateway.merchant_webhook', 'LG003 gateway.merchant_webhook is');
    RAISE NOTICE 'ok: webhooks are never deleted';
END $$;

-- Where customers return to ---------------------------------------------------------------------

DO $$
DECLARE
    change TEXT := 'UPDATE gateway.merchant SET return_url = %L, row_version = row_version + 1 WHERE client_id = ''merchant-036''';
    bad TEXT;
BEGIN
    IF (SELECT return_url FROM gateway.merchant WHERE client_id = 'merchant-036') IS NOT NULL THEN
        RAISE EXCEPTION 'FAILED: an account opens with a return URL';
    END IF;
    FOREACH bad IN ARRAY ARRAY[
        '', 'shop.example.com', 'javascript:alert(1)', 'https://', ' https://shop.example.com', 'https://shop.example.com/a b', E'https://shop.example.com/\n',
        U&'https://\0455hop.example.com/', 'https://shop.example.com/' || repeat('a', 976)] LOOP
        PERFORM pg_temp.must_refuse('the return URL ' || bad, format(change, bad), 'merchant_return_url_check');
    END LOOP;
    EXECUTE format(change, 'https://shop.example.com/' || repeat('a', 975));
    EXECUTE format(change, NULL);
    RAISE NOTICE 'ok: a merchant may have a return URL: a whole one, in plain ASCII, of at most 1,000 characters';
END $$;

-- The merchant's history ------------------------------------------------------------------------

DO $$
DECLARE
    acting TEXT := 'INSERT INTO gateway.merchant_action (client_id, sequence, action, actor, reason, occurred_at) VALUES (''merchant-036'', %s, %L, %L, %L, now())';
    n INTEGER := 0;
    kind TEXT;
BEGIN
    FOREACH kind IN ARRAY ARRAY[
        'KEY_CREATED', 'KEY_REVOKED', 'SIGN_IN_SET', 'WEBHOOK_SET', 'WEBHOOK_SECRET_REPLACED', 'WEBHOOK_REMOVED', 'RETURN_URL_SET', 'RETURN_URL_REMOVED'] LOOP
        n := n + 1;
        PERFORM pg_temp.must_refuse(kind || ' by staff without a reason', format(acting, n, kind, 'asha', NULL), 'ck_merchant_action_reason');
        PERFORM pg_temp.must_refuse(kind || ' by staff with a blank reason', format(acting, n, kind, 'asha', ' '), 'ck_merchant_action_reason');
        EXECUTE format(acting, n, kind, 'merchant-036', NULL);
        n := n + 1;
        EXECUTE format(acting, n, kind, 'asha', 'Because.');
    END LOOP;
    RAISE NOTICE 'ok: a merchant gives no reason for what it does itself, and staff do for the same';

    FOREACH kind IN ARRAY ARRAY[
        'OPENED', 'ACTIVATED', 'SUSPENDED', 'RESUMED', 'RENAMED', 'TIER_CHANGED', 'TERMS_CHANGED', 'INVITED', 'SIGN_IN_REMOVED'] LOOP
        n := n + 1;
        PERFORM pg_temp.must_refuse(kind || ' without a reason', format(acting, n, kind, 'merchant-036', NULL), 'ck_merchant_action_reason');
        EXECUTE format(acting, n, kind, 'asha', 'Because.');
    END LOOP;
    RAISE NOTICE 'ok: what only staff do always has a reason';

    PERFORM pg_temp.must_refuse('something unknown done', format(acting, n + 1, 'WEBHOOK_CALLED', 'asha', 'Because.'), 'merchant_action_action_check');
    RAISE NOTICE 'ok: an action is a known one';
END $$;

ROLLBACK;
