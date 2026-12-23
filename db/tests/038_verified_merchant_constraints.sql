-- Constraint tests for 038_verified_merchants. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/038_verified_merchant_constraints.sql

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

CREATE FUNCTION pg_temp.new_merchant(merchant TEXT) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.api_client (client_id, display_name, role, source) VALUES (merchant, merchant, 'MERCHANT', 'GATEWAY');
    INSERT INTO gateway.merchant (client_id, name, status, tier, opened_at, row_version)
    VALUES (merchant, 'Acme Books', 'ONBOARDING', 'STANDARD', '2026-12-23T00:00:00Z', 1);
$$;

-- A business the merchant sent.
CREATE FUNCTION pg_temp.new_business(merchant TEXT, status TEXT) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.merchant_business_check (
        check_id, client_id, status, registration, provider, reference, registered_name, name_match, findings, sent_at, since)
    VALUES (
        gen_random_uuid(), merchant, status, 'XXXX0001', 'a-company', 'chk_1', 'Acme Books', 'MATCHED', '{}', '2026-12-23T00:00:00Z',
        '2026-12-23T00:00:00Z');
$$;

-- Moves the business the merchant sent last on.
CREATE FUNCTION pg_temp.move_business(merchant TEXT, new_status TEXT) RETURNS VOID LANGUAGE sql AS $$
    UPDATE gateway.merchant_business_check SET status = new_status
     WHERE check_number = (SELECT max(check_number) FROM gateway.merchant_business_check WHERE client_id = merchant);
$$;

CREATE FUNCTION pg_temp.change(merchant TEXT, change TEXT) RETURNS TEXT LANGUAGE sql AS $$
    SELECT format('UPDATE gateway.merchant SET %s, row_version = row_version + 1 WHERE client_id = %L', change, merchant);
$$;

-- Neither step can be taken by the merchant as its business stands.
CREATE FUNCTION pg_temp.must_wait(merchant TEXT, business TEXT) RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    expected TEXT := 'LG004 merchant ' || merchant || ': its business must be verified first';
BEGIN
    PERFORM pg_temp.must_refuse('activated ' || business, pg_temp.change(merchant, $q$status = 'ACTIVE'$q$), expected);
    PERFORM pg_temp.must_refuse('put on the higher limits ' || business, pg_temp.change(merchant, $q$tier = 'VERIFIED'$q$), expected);
END $$;

-- Before its business is verified ---------------------------------------------------------------

DO $$
BEGIN
    PERFORM pg_temp.new_merchant('merchant-038');
    PERFORM pg_temp.new_merchant('another-038');
    PERFORM pg_temp.new_business('another-038', 'APPROVED');

    PERFORM pg_temp.must_wait('merchant-038', 'with only another merchant''s business verified');
    PERFORM pg_temp.new_business('merchant-038', 'UNDER_REVIEW');
    PERFORM pg_temp.must_wait('merchant-038', 'while its business waits for a reviewer');
    PERFORM pg_temp.move_business('merchant-038', 'REJECTED');
    PERFORM pg_temp.must_wait('merchant-038', 'with its business rejected');
    PERFORM pg_temp.new_business('merchant-038', 'APPROVED');
    PERFORM pg_temp.move_business('merchant-038', 'REVOKED');
    PERFORM pg_temp.must_wait('merchant-038', 'with the approval of its business taken back');
    RAISE NOTICE 'ok: without a verified business a merchant takes no payments and stays on the standard limits';

    EXECUTE pg_temp.change('merchant-038', $q$name = 'Globex Tea', fixed_fee = 2, return_url = 'https://globex.example/thanks'$q$);
    RAISE NOTICE 'ok: everything else about it can change meanwhile';
END $$;

-- Once it is verified ---------------------------------------------------------------------------

DO $$
BEGIN
    PERFORM pg_temp.new_business('merchant-038', 'APPROVED');
    EXECUTE pg_temp.change('merchant-038', $q$tier = 'VERIFIED'$q$);
    EXECUTE pg_temp.change('merchant-038', $q$status = 'ACTIVE'$q$);
    PERFORM pg_temp.new_merchant('both-038');
    PERFORM pg_temp.new_business('both-038', 'APPROVED');
    EXECUTE pg_temp.change('both-038', $q$status = 'ACTIVE', tier = 'VERIFIED'$q$);
    RAISE NOTICE 'ok: with a verified business a merchant can be activated and put on the higher limits';

    EXECUTE pg_temp.change('merchant-038', $q$status = 'SUSPENDED', tier = 'STANDARD'$q$);
    PERFORM pg_temp.move_business('merchant-038', 'REVOKED');
    PERFORM pg_temp.must_wait('merchant-038', 'while suspended, with the approval taken back');
    PERFORM pg_temp.new_business('merchant-038', 'APPROVED');
    EXECUTE pg_temp.change('merchant-038', $q$status = 'ACTIVE'$q$);
    RAISE NOTICE 'ok: a suspended merchant takes payments again only with a verified business';
END $$;

-- From before there was a check -----------------------------------------------------------------

DO $$
BEGIN
    PERFORM pg_temp.new_merchant('before-038');
    ALTER TABLE gateway.merchant DISABLE TRIGGER merchant_guard;
    EXECUTE pg_temp.change('before-038', $q$status = 'ACTIVE', tier = 'VERIFIED'$q$);
    ALTER TABLE gateway.merchant ENABLE TRIGGER merchant_guard;

    EXECUTE pg_temp.change('before-038', $q$name = 'Globex Tea'$q$);
    EXECUTE pg_temp.change('before-038', $q$status = 'SUSPENDED'$q$);
    PERFORM pg_temp.must_refuse('resumed without a business', pg_temp.change('before-038', $q$status = 'ACTIVE'$q$), 'LG004 merchant before-038: its business');
    EXECUTE pg_temp.change('before-038', $q$tier = 'STANDARD'$q$);
    PERFORM pg_temp.must_wait('before-038', 'after it had been both without a business');
    RAISE NOTICE 'ok: a merchant that was active, or on the higher limits, before there was a check stays so until it is changed';
END $$;

ROLLBACK;
