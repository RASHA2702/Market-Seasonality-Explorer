-- Constraint tests for 042_wallet_people. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/042_wallet_people_constraints.sql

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
CREATE FUNCTION pg_temp.id(n INTEGER) RETURNS UUID LANGUAGE sql IMMUTABLE AS $$ SELECT ('e0420000-0000-0000-0000-' || lpad(n::TEXT, 12, '0'))::UUID $$;

-- Somebody with a wallet, who signed up on 1 March 2026 at noon in India.
CREATE FUNCTION pg_temp.sign_up(n INTEGER) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.wallet (wallet_id, holder_name, opened_at) VALUES (pg_temp.id(n), NULL, '2026-03-01T06:30:00Z');
    INSERT INTO wallet.balance (wallet_id, asset_key, issuer, amount, movement_count, row_version)
    VALUES (pg_temp.id(n), 'INR', 'sandbox-wallet-issuer', 0, 0, 1);
    INSERT INTO wallet.holder (wallet_id, address, password_hash, signed_up_at)
    VALUES (pg_temp.id(n), 'visitor-' || n || '@example.com', 'pbkdf2-sha256:600000:' || repeat('s', 22) || ':' || repeat('h', 43), '2026-03-01T06:30:00Z');
$$;

CREATE FUNCTION pg_temp.send_papers(
    n INTEGER,
    p_wallet INTEGER DEFAULT 1,
    p_status TEXT DEFAULT 'UNDER_REVIEW',
    p_passport TEXT DEFAULT 'XXXX2341',
    p_visa TEXT DEFAULT 'XXXX0030',
    p_provider TEXT DEFAULT 'a-company',
    p_reference TEXT DEFAULT 'check-1',
    p_person TEXT DEFAULT 'person-maya',
    p_name TEXT DEFAULT 'Maya Testperson',
    p_nationality TEXT DEFAULT 'UTO',
    p_until DATE DEFAULT '2026-03-31',
    p_findings TEXT[] DEFAULT '{}',
    p_sent_at TIMESTAMPTZ DEFAULT '2026-03-01T06:30:00Z',
    p_since TIMESTAMPTZ DEFAULT '2026-03-01T06:30:00Z') RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.person_check (
        check_id, wallet_id, status, passport, visa, provider, reference, person_reference, person_name, nationality, visa_until, findings, sent_at, since)
    VALUES (pg_temp.id(n), pg_temp.id(p_wallet), p_status, p_passport, p_visa, p_provider, p_reference, p_person, p_name, p_nationality, p_until, p_findings, p_sent_at, p_since);
$$;

CREATE FUNCTION pg_temp.act(
    n INTEGER, p_wallet INTEGER, p_action TEXT, p_reviewer TEXT DEFAULT NULL, p_reason TEXT DEFAULT NULL, p_check INTEGER DEFAULT NULL,
    p_at TIMESTAMPTZ DEFAULT '2026-03-01T08:00:00Z') RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO wallet.holder_action (wallet_id, sequence, action, reviewer, reason, check_id, occurred_at)
    VALUES (pg_temp.id(p_wallet), n, p_action, p_reviewer, p_reason, pg_temp.id(p_check), p_at);
$$;

-- What staff decide about papers, with their name on record under the next number.
CREATE FUNCTION pg_temp.decide(n INTEGER, p_status TEXT, p_at TIMESTAMPTZ DEFAULT '2026-03-01T08:00:00Z') RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    subject UUID;
BEGIN
    UPDATE wallet.person_check SET status = p_status, since = p_at WHERE check_id = pg_temp.id(n) RETURNING wallet_id INTO STRICT subject;
    INSERT INTO wallet.holder_action (wallet_id, sequence, action, reviewer, reason, check_id, occurred_at)
    SELECT subject, coalesce(max(sequence), 0) + 1,
           CASE p_status WHEN 'APPROVED' THEN 'PAPERS_APPROVED' WHEN 'REJECTED' THEN 'PAPERS_REJECTED' ELSE 'APPROVAL_REVOKED' END,
           'asha', 'Saw both papers', pg_temp.id(n), p_at
    FROM wallet.holder_action WHERE wallet_id = subject;
END $$;

-- Adds a rupee to a wallet, with its entry in the books.
CREATE FUNCTION pg_temp.add_a_rupee(p_wallet INTEGER, p_at TIMESTAMPTZ DEFAULT '2026-03-01T09:00:00Z') RETURNS VOID LANGUAGE plpgsql AS $$
DECLARE
    movement UUID := gen_random_uuid();
    entry UUID := gen_random_uuid();
    held NUMERIC;
    n INTEGER;
BEGIN
    UPDATE wallet.balance SET amount = amount + 1, movement_count = movement_count + 1, row_version = row_version + 1
    WHERE wallet_id = pg_temp.id(p_wallet) RETURNING amount, movement_count INTO STRICT held, n;
    INSERT INTO wallet.movement (movement_id, wallet_id, asset_key, number, kind, change, balance_after, description, request_id, occurred_at)
    VALUES (movement, pg_temp.id(p_wallet), 'INR', n, 'MONEY_ADDED', 1, held, 'Test money', movement::TEXT, p_at);
    INSERT INTO ledger.journal_entry (entry_id, kind, order_id, posted_at) VALUES (entry, 'WALLET_TEST', movement, p_at);
    INSERT INTO ledger.journal_line (entry_id, line_number, account_code, asset_key, side, amount) VALUES
        (entry, 1, 'liabilities:wallet_balances', 'INR', 'CREDIT', 1),
        (entry, 2, 'assets:wallet_funds:sandbox-wallet-issuer', 'INR', 'DEBIT', 1);
END $$;

-- What may be left out ---------------------------------------------------------------------------

DO $$
DECLARE
    may_be_missing TEXT;
BEGIN
    SELECT string_agg(table_name || '.' || column_name, ', ' ORDER BY table_name, column_name) INTO may_be_missing
    FROM information_schema.columns
    WHERE table_schema = 'wallet' AND table_name IN ('holder', 'person_check', 'holder_action') AND is_nullable = 'YES';
    IF may_be_missing IS DISTINCT FROM
        'holder.frozen_by_holder_at, holder.frozen_by_staff_at, holder_action.check_id, holder_action.reason, holder_action.reviewer' THEN
        RAISE EXCEPTION 'FAILED: these may be missing: %', may_be_missing;
    END IF;
    RAISE NOTICE 'ok: only what is not always there may be left out';
END $$;

-- Changing and freezing -------------------------------------------------------------------------

DO $$
DECLARE
    change TEXT := 'UPDATE wallet.holder SET row_version = row_version + 1, %s WHERE wallet_id = pg_temp.id(1)';
    mark TEXT;
BEGIN
    PERFORM pg_temp.sign_up(1);
    IF (SELECT (sign_outs, row_version) IS DISTINCT FROM (0, 1) FROM wallet.holder WHERE wallet_id = pg_temp.id(1)) THEN
        RAISE EXCEPTION 'FAILED: somebody who has just signed up was signed out before, or changed';
    END IF;
    PERFORM pg_temp.must_refuse('a change made twice', $q$UPDATE wallet.holder SET address = 'other@example.com' WHERE wallet_id = pg_temp.id(1)$q$, 'WA006 the person');
    PERFORM pg_temp.must_refuse('a change that skips one', 'UPDATE wallet.holder SET row_version = row_version + 2 WHERE wallet_id = pg_temp.id(1)', 'WA006 the person');
    PERFORM pg_temp.must_refuse('another wallet', format(change, 'wallet_id = pg_temp.id(9)'), 'WA006 wallet');
    PERFORM pg_temp.must_refuse('another day of signing up', format(change, $q$signed_up_at = signed_up_at - INTERVAL '1 day'$q$), 'WA006 wallet');
    PERFORM pg_temp.must_refuse('a sign-out taken back', format(change, 'sign_outs = -1'), 'WA006 wallet');
    PERFORM pg_temp.must_refuse('fewer sign-outs than none',
        $q$INSERT INTO wallet.holder (wallet_id, address, password_hash, signed_up_at, sign_outs)
           SELECT wallet_id, 'x@example.com', password_hash, signed_up_at, -1 FROM wallet.holder$q$, 'holder_sign_outs_check');
    PERFORM pg_temp.must_refuse('no version',
        $q$INSERT INTO wallet.holder (wallet_id, address, password_hash, signed_up_at, row_version)
           SELECT wallet_id, 'x@example.com', password_hash, signed_up_at, 0 FROM wallet.holder$q$, 'holder_row_version_check');
    RAISE NOTICE 'ok: a change is made to the latest version only, and nobody who was signed out is signed in again';

    FOREACH mark IN ARRAY ARRAY['frozen_by_holder_at', 'frozen_by_staff_at'] LOOP
        PERFORM pg_temp.must_refuse('a freeze that leaves people signed in', format(change, mark || $q$ = '2026-03-01T07:00:00Z'$q$), 'WA006 wallet e0420000-0000-0000-0000-000000000001: a freeze signs');
        PERFORM pg_temp.must_accept(format(change, mark || $q$ = '2026-03-01T07:00:00Z', sign_outs = sign_outs + 1$q$));
        PERFORM pg_temp.must_refuse('a freeze moved in time', format(change, mark || $q$ = '2026-03-01T07:00:01Z', sign_outs = sign_outs + 1$q$), 'WA006 wallet e0420000-0000-0000-0000-000000000001: a freeze keeps');
        PERFORM pg_temp.must_accept(format(change, 'sign_outs = sign_outs + 1'));
        PERFORM pg_temp.must_accept(format(change, mark || ' = ' || mark));
        PERFORM pg_temp.must_accept(format(change, mark || ' = NULL'));
    END LOOP;
    RAISE NOTICE 'ok: whoever freezes a wallet signs everybody out, and a freeze can be lifted but not moved';
END $$;

-- The day in India ------------------------------------------------------------------------------

DO $$
DECLARE
    zone TEXT;
    is_right BOOLEAN;
BEGIN
    FOREACH zone IN ARRAY ARRAY['UTC', 'Asia/Tokyo', 'America/New_York'] LOOP
        PERFORM set_config('timezone', zone, TRUE);
        -- EXECUTE, because a plan that is kept would keep the first answer.
        EXECUTE $q$SELECT wallet.day_in_india('2026-03-31T18:29:59Z') = '2026-03-31' AND wallet.day_in_india('2026-03-31T18:30:00Z') = '2026-04-01'$q$ INTO is_right;
        IF NOT is_right THEN
            RAISE EXCEPTION 'FAILED: a day in India ends at another time when it is asked for from %', zone;
        END IF;
    END LOOP;
    PERFORM set_config('timezone', 'UTC', TRUE);
    RAISE NOTICE 'ok: a day in India ends at midnight there, wherever the question comes from';
END $$;

-- The papers ------------------------------------------------------------------------------------

DO $$
DECLARE
    bad TEXT;
    change TEXT;
BEGIN
    PERFORM pg_temp.must_refuse('papers of nobody', 'SELECT pg_temp.send_papers(101, 9)', 'person_check_wallet_id_fkey');
    FOREACH bad IN ARRAY ARRAY['TEST12341', 'TEST2341', 'XXXX12341', 'AXXXX2341', 'XXX2341', 'XXXX234', 'xxxx2341', 'XXXX234q', '', E'XXXX2341\n'] LOOP
        PERFORM pg_temp.must_refuse('the passport ' || bad, format('SELECT pg_temp.send_papers(101, p_passport => %L)', bad), 'person_check_passport_check');
        PERFORM pg_temp.must_refuse('the visa ' || bad, format('SELECT pg_temp.send_papers(101, p_visa => %L)', bad), 'person_check_visa_check');
    END LOOP;
    RAISE NOTICE 'ok: of a passport and a visa only the last four characters are stored';

    FOREACH bad IN ARRAY ARRAY['', '   '] LOOP
        PERFORM pg_temp.must_refuse('no company', format('SELECT pg_temp.send_papers(101, p_provider => %L)', bad), 'person_check_provider_check');
        PERFORM pg_temp.must_refuse('no reference', format('SELECT pg_temp.send_papers(101, p_reference => %L)', bad), 'person_check_reference_check');
        PERFORM pg_temp.must_refuse('nobody', format('SELECT pg_temp.send_papers(101, p_person => %L)', bad), 'person_check_person_reference_check');
        PERFORM pg_temp.must_refuse('no name', format('SELECT pg_temp.send_papers(101, p_name => %L)', bad), 'person_check_person_name_check');
    END LOOP;
    PERFORM pg_temp.must_refuse('a long company', $q$SELECT pg_temp.send_papers(101, p_provider => repeat('x', 65))$q$, 'person_check_provider_check');
    PERFORM pg_temp.must_refuse('a long reference', $q$SELECT pg_temp.send_papers(101, p_reference => repeat('x', 129))$q$, 'person_check_reference_check');
    PERFORM pg_temp.must_refuse('a long person', $q$SELECT pg_temp.send_papers(101, p_person => repeat('x', 129))$q$, 'person_check_person_reference_check');
    PERFORM pg_temp.must_refuse('a long name', $q$SELECT pg_temp.send_papers(101, p_name => repeat('x', 201))$q$, 'person_check_person_name_check');
    FOREACH bad IN ARRAY ARRAY['', 'UT', 'UTOP', 'uto', 'U1O', E'UTO\n'] LOOP
        PERFORM pg_temp.must_refuse('the country ' || bad, format('SELECT pg_temp.send_papers(101, p_nationality => %L)', bad), 'person_check_nationality_check');
    END LOOP;
    PERFORM pg_temp.must_refuse('a finding nobody knows', $q$SELECT pg_temp.send_papers(101, p_findings => '{HOLDS_PUBLIC_OFFICE,RUDE}')$q$, 'person_check_findings_check');
    PERFORM pg_temp.must_refuse('a decision before the papers', $q$SELECT pg_temp.send_papers(101, p_since => '2026-03-01T06:29:59Z')$q$, 'ck_person_check_times');
    RAISE NOTICE 'ok: what the company said about somebody is complete and in its form';

    FOREACH bad IN ARRAY ARRAY['APPROVED', 'REJECTED', 'REVOKED', 'REPLACED'] LOOP
        PERFORM pg_temp.must_refuse('papers that start ' || bad, format('SELECT pg_temp.send_papers(101, p_status => %L)', bad), 'WA008 papers e0420000-0000-0000-0000-000000000101: staff');
    END LOOP;
    PERFORM pg_temp.send_papers(101, p_passport => 'XXXXAB1Z', p_visa => 'XXXX9ZYA', p_provider => repeat('x', 64), p_reference => repeat('x', 128), p_person => repeat('x', 128), p_name => repeat('x', 200),
        p_findings => '{HOLDS_PUBLIC_OFFICE,PASSPORT_REPORTED_LOST,ON_SANCTIONS_LIST}');
    PERFORM pg_temp.must_refuse('a status nobody knows', $q$UPDATE wallet.person_check SET status = 'MAYBE' WHERE check_id = pg_temp.id(101)$q$, 'WA008 papers');
    PERFORM pg_temp.must_refuse('second papers while the first wait', 'SELECT pg_temp.send_papers(102)', 'uq_person_check_open');
    FOREACH change IN ARRAY ARRAY[
        'check_id = pg_temp.id(109)', $q$passport = 'XXXX9999'$q$, $q$visa = 'XXXX9999'$q$, $q$provider = 'another'$q$,
        $q$reference = 'another'$q$, $q$person_reference = 'another'$q$, $q$person_name = 'Another'$q$, $q$nationality = 'XXA'$q$, $q$visa_until = '2027-01-01'$q$,
        $q$findings = '{}'$q$, $q$sent_at = '2026-02-28T00:00:00Z'$q$, 'check_number = DEFAULT'] LOOP
        PERFORM pg_temp.must_refuse('other papers: ' || change, 'UPDATE wallet.person_check SET ' || change || ' WHERE check_id = pg_temp.id(101)', 'WA008 papers e0420000-0000-0000-0000-000000000101: only');
    END LOOP;
    PERFORM pg_temp.sign_up(2);
    PERFORM pg_temp.must_refuse('two papers with one ID', 'SELECT pg_temp.send_papers(101, 2)', 'person_check_pkey');
    PERFORM pg_temp.must_refuse('papers of somebody else', 'UPDATE wallet.person_check SET wallet_id = pg_temp.id(2) WHERE check_id = pg_temp.id(101)', 'WA008 papers e0420000-0000-0000-0000-000000000101: only');
    PERFORM pg_temp.must_refuse('a decision that changes nothing', $q$UPDATE wallet.person_check SET since = '2026-03-02T00:00:00Z' WHERE check_id = pg_temp.id(101)$q$, 'cannot go from UNDER_REVIEW to UNDER_REVIEW');
    RAISE NOTICE 'ok: papers wait for staff, one at a time, and are never edited';

    ALTER TABLE wallet.person_check DISABLE TRIGGER person_check_guard;
    PERFORM pg_temp.must_refuse('a status nobody knows, without the guard', $q$SELECT pg_temp.send_papers(109, 2, 'MAYBE')$q$, 'person_check_status_check');
    ALTER TABLE wallet.person_check ENABLE TRIGGER person_check_guard;
    RAISE NOTICE 'ok: papers have one of five states, also without the guard';
END $$;

-- What staff decide -----------------------------------------------------------------------------

DO $$
DECLARE
    states CONSTANT TEXT[] := ARRAY['UNDER_REVIEW', 'APPROVED', 'REJECTED', 'REVOKED', 'REPLACED'];
    finding TEXT;
    n INTEGER := 200;
    step TEXT[];
BEGIN
    IF NOT (SELECT tginitdeferred FROM pg_trigger WHERE tgname = 'person_check_decision_is_on_record') THEN
        RAISE EXCEPTION 'FAILED: papers can be decided about only after the record of it was written';
    END IF;
    RAISE NOTICE 'ok: a decision and the record of it are looked at together, when the transaction ends';

    PERFORM pg_temp.must_refuse('somebody on a sanctions list with a lost passport', $q$SELECT pg_temp.decide(101, 'APPROVED')$q$, 'ck_person_check_not_blocked');
    PERFORM pg_temp.must_accept($q$SELECT pg_temp.decide(101, 'REJECTED')$q$);
    FOREACH finding IN ARRAY ARRAY['PASSPORT_REPORTED_LOST', 'ON_SANCTIONS_LIST'] LOOP
        n := n + 1;
        PERFORM pg_temp.send_papers(n, p_findings => ARRAY[finding]);
        PERFORM pg_temp.must_refuse('somebody approved with ' || finding, format($q$SELECT pg_temp.decide(%s, 'APPROVED')$q$, n), 'ck_person_check_not_blocked');
        PERFORM pg_temp.must_accept(format($q$SELECT pg_temp.decide(%s, 'REJECTED')$q$, n));
    END LOOP;
    RAISE NOTICE 'ok: somebody on a sanctions list, or with a passport that was reported lost, is never approved';

    PERFORM pg_temp.send_papers(210, p_findings => '{HOLDS_PUBLIC_OFFICE}');
    PERFORM pg_temp.must_refuse('an approval that nobody gave',
        $q$UPDATE wallet.person_check SET status = 'APPROVED', since = '2026-03-01T08:00:00Z' WHERE check_id = pg_temp.id(210)$q$, 'WA008 papers e0420000-0000-0000-0000-000000000210: nobody');
    PERFORM pg_temp.must_refuse('an approval with the record of a refusal',
        $q$UPDATE wallet.person_check SET status = 'APPROVED', since = '2026-03-01T08:00:00Z' WHERE check_id = pg_temp.id(210);
           SELECT pg_temp.act(90, 1, 'PAPERS_REJECTED', 'asha', 'No', 210)$q$, 'WA008 papers e0420000-0000-0000-0000-000000000210: nobody');
    PERFORM pg_temp.must_refuse('an approval with the record of another time',
        $q$UPDATE wallet.person_check SET status = 'APPROVED', since = '2026-03-01T08:00:01Z' WHERE check_id = pg_temp.id(210);
           SELECT pg_temp.act(90, 1, 'PAPERS_APPROVED', 'asha', 'Yes', 210)$q$, 'WA008 papers e0420000-0000-0000-0000-000000000210: nobody');
    PERFORM pg_temp.must_refuse('an approval with the record of other papers',
        $q$UPDATE wallet.person_check SET status = 'APPROVED', since = '2026-03-01T08:00:00Z' WHERE check_id = pg_temp.id(210);
           SELECT pg_temp.act(90, 1, 'PAPERS_APPROVED', 'asha', 'Yes', 101)$q$, 'WA008 papers e0420000-0000-0000-0000-000000000210: nobody');
    PERFORM pg_temp.must_refuse('an approval on record for somebody else',
        $q$UPDATE wallet.person_check SET status = 'APPROVED', since = '2026-03-01T08:00:00Z' WHERE check_id = pg_temp.id(210);
           SELECT pg_temp.act(90, 2, 'PAPERS_APPROVED', 'asha', 'Yes', 210)$q$, 'WA008 papers e0420000-0000-0000-0000-000000000210: nobody');
    PERFORM pg_temp.must_refuse('a refusal that nobody gave',
        $q$UPDATE wallet.person_check SET status = 'REJECTED', since = '2026-03-01T08:00:00Z' WHERE check_id = pg_temp.id(210)$q$, 'WA008 papers e0420000-0000-0000-0000-000000000210: nobody');
    PERFORM pg_temp.must_accept($q$SELECT pg_temp.decide(210, 'APPROVED')$q$);
    PERFORM pg_temp.must_refuse('an approval that nobody took back',
        $q$UPDATE wallet.person_check SET status = 'REVOKED', since = '2026-03-02T08:00:00Z' WHERE check_id = pg_temp.id(210)$q$, 'WA008 papers e0420000-0000-0000-0000-000000000210: nobody');
    PERFORM pg_temp.must_refuse('new papers while the old ones are approved', 'SELECT pg_temp.send_papers(211)', 'uq_person_check_open');
    RAISE NOTICE 'ok: every decision has the name of whoever made it';

    -- Nothing but these four steps, whoever is on record for it. The visa of 210 ended with 31 March in India.
    FOREACH step SLICE 1 IN ARRAY ARRAY[
        ['210', 'UNDER_REVIEW'], ['210', 'REJECTED'], ['210', 'APPROVED'],
        ['101', 'UNDER_REVIEW'], ['101', 'APPROVED'], ['101', 'REVOKED'], ['101', 'REPLACED'], ['101', 'REJECTED']] LOOP
        PERFORM pg_temp.must_refuse('papers ' || step[1] || ' becoming ' || step[2],
            format('UPDATE wallet.person_check SET status = %L WHERE check_id = pg_temp.id(%s)', step[2], step[1]), 'WA008 papers e0420000-0000-0000-0000-000000000' || step[1] || ' cannot go');
    END LOOP;
    PERFORM pg_temp.must_refuse('papers replaced while the visa runs',
        $q$UPDATE wallet.person_check SET status = 'REPLACED', since = '2026-03-31T18:29:59Z' WHERE check_id = pg_temp.id(210)$q$, 'WA008 papers e0420000-0000-0000-0000-000000000210: the visa has not');
    PERFORM pg_temp.must_accept($q$UPDATE wallet.person_check SET status = 'REPLACED', since = '2026-03-31T18:30:00Z' WHERE check_id = pg_temp.id(210)$q$);
    FOREACH finding IN ARRAY states LOOP
        PERFORM pg_temp.must_refuse('replaced papers becoming ' || finding, format('UPDATE wallet.person_check SET status = %L WHERE check_id = pg_temp.id(210)', finding), 'cannot go from REPLACED to ' || finding);
    END LOOP;

    PERFORM pg_temp.send_papers(211, p_person => 'person-ravi', p_until => '2026-04-30', p_sent_at => '2026-03-31T18:30:00Z', p_since => '2026-03-31T18:30:00Z');
    PERFORM pg_temp.must_refuse('Ravi in a wallet whose approval for Maya is over', $q$SELECT pg_temp.decide(211, 'APPROVED', '2026-03-31T18:30:00Z')$q$, 'WA008 papers e0420000-0000-0000-0000-000000000211: wallet');
    PERFORM pg_temp.must_accept($q$SELECT pg_temp.decide(211, 'REJECTED', '2026-03-31T18:30:00Z')$q$);

    PERFORM pg_temp.send_papers(212, p_until => '2026-04-01', p_sent_at => '2026-03-31T18:30:00Z', p_since => '2026-03-31T18:30:00Z');
    PERFORM pg_temp.must_refuse('waiting papers replaced', $q$UPDATE wallet.person_check SET status = 'REPLACED', since = '2026-05-01T00:00:00Z' WHERE check_id = pg_temp.id(212)$q$, 'cannot go from UNDER_REVIEW to REPLACED');
    PERFORM pg_temp.must_refuse('waiting papers revoked', $q$UPDATE wallet.person_check SET status = 'REVOKED' WHERE check_id = pg_temp.id(212)$q$, 'cannot go from UNDER_REVIEW to REVOKED');
    PERFORM pg_temp.must_refuse('an approval after the visa', $q$SELECT pg_temp.decide(212, 'APPROVED', '2026-04-01T18:30:00Z')$q$, 'WA008 papers e0420000-0000-0000-0000-000000000212: the visa has ended');
    PERFORM pg_temp.must_accept($q$SELECT pg_temp.decide(212, 'APPROVED', '2026-04-01T18:29:59Z')$q$);
    PERFORM pg_temp.must_accept($q$SELECT pg_temp.decide(212, 'REVOKED', '2026-05-01T00:00:00Z')$q$); -- also when the visa has ended
    FOREACH finding IN ARRAY states LOOP
        PERFORM pg_temp.must_refuse('revoked papers becoming ' || finding, format('UPDATE wallet.person_check SET status = %L WHERE check_id = pg_temp.id(212)', finding), 'cannot go from REVOKED to ' || finding);
    END LOOP;
    RAISE NOTICE 'ok: papers are approved while the visa runs, and make way for others when it has ended';
END $$;

-- One person, one wallet ------------------------------------------------------------------------

DO $$
BEGIN
    PERFORM pg_temp.send_papers(301, p_person => 'person-ravi');
    PERFORM pg_temp.must_refuse('a wallet that was Maya''s approved for Ravi', $q$SELECT pg_temp.decide(301, 'APPROVED')$q$, 'WA008 papers e0420000-0000-0000-0000-000000000301: wallet');
    PERFORM pg_temp.must_accept($q$SELECT pg_temp.decide(301, 'REJECTED')$q$);
    PERFORM pg_temp.send_papers(302, p_provider => 'another-company');
    PERFORM pg_temp.must_refuse('the same name with another company', $q$SELECT pg_temp.decide(302, 'APPROVED')$q$, 'WA008 papers e0420000-0000-0000-0000-000000000302: wallet');
    PERFORM pg_temp.must_accept($q$SELECT pg_temp.decide(302, 'REJECTED')$q$);
    PERFORM pg_temp.send_papers(303);
    PERFORM pg_temp.must_accept($q$SELECT pg_temp.decide(303, 'APPROVED')$q$);

    PERFORM pg_temp.sign_up(7);
    PERFORM pg_temp.send_papers(311, 7, p_person => 'person-lena');
    PERFORM pg_temp.must_accept($q$SELECT pg_temp.decide(311, 'APPROVED')$q$);
    PERFORM pg_temp.must_accept($q$SELECT pg_temp.decide(311, 'REVOKED')$q$);
    PERFORM pg_temp.send_papers(312, 7, p_person => 'person-omar');
    PERFORM pg_temp.must_refuse('Omar in a wallet whose approval for Lena was taken back', $q$SELECT pg_temp.decide(312, 'APPROVED')$q$, 'WA008 papers e0420000-0000-0000-0000-000000000312: wallet');
    RAISE NOTICE 'ok: a wallet stays with the person it was approved for';

    PERFORM pg_temp.send_papers(304, 2);
    PERFORM pg_temp.must_refuse('a second approved wallet for Maya', $q$SELECT pg_temp.decide(304, 'APPROVED')$q$, 'uq_person_check_person');
    PERFORM pg_temp.must_accept($q$SELECT pg_temp.decide(303, 'REVOKED')$q$);
    PERFORM pg_temp.must_accept($q$SELECT pg_temp.decide(304, 'APPROVED')$q$);
    PERFORM pg_temp.sign_up(3);
    PERFORM pg_temp.send_papers(305, 3, p_person => 'person-ravi');
    PERFORM pg_temp.must_accept($q$SELECT pg_temp.decide(305, 'APPROVED')$q$);
    PERFORM pg_temp.sign_up(4);
    PERFORM pg_temp.send_papers(306, 4, p_provider => 'another-company', p_person => 'person-ravi');
    PERFORM pg_temp.must_accept($q$SELECT pg_temp.decide(306, 'APPROVED')$q$); -- whoever another company calls so is somebody else
    RAISE NOTICE 'ok: a person has one approved wallet';
END $$;

-- Whose money moves -----------------------------------------------------------------------------

DO $$
DECLARE
    freezing TEXT := 'UPDATE wallet.holder SET row_version = row_version + 1, sign_outs = sign_outs + 1, %s WHERE wallet_id = pg_temp.id(3)';
    mark TEXT;
BEGIN
    PERFORM pg_temp.sign_up(5);
    PERFORM pg_temp.must_refuse('money of somebody without papers', 'SELECT pg_temp.add_a_rupee(5)', 'WA007 wallet e0420000-0000-0000-0000-000000000005: the papers');
    PERFORM pg_temp.send_papers(401, 5, p_person => 'person-nina');
    PERFORM pg_temp.must_refuse('money of somebody whose papers wait', 'SELECT pg_temp.add_a_rupee(5)', 'WA007 wallet e0420000-0000-0000-0000-000000000005: the papers');
    PERFORM pg_temp.must_accept($q$SELECT pg_temp.decide(401, 'APPROVED')$q$);
    PERFORM pg_temp.must_accept('SELECT pg_temp.add_a_rupee(5)');
    PERFORM pg_temp.must_accept($q$SELECT pg_temp.add_a_rupee(5, '2026-03-31T18:29:59Z')$q$);
    PERFORM pg_temp.must_refuse('money after the visa', $q$SELECT pg_temp.add_a_rupee(5, '2026-03-31T18:30:00Z')$q$, 'WA007 wallet e0420000-0000-0000-0000-000000000005: the papers');
    PERFORM pg_temp.must_accept($q$SELECT pg_temp.decide(401, 'REVOKED')$q$);
    PERFORM pg_temp.must_refuse('money of somebody no longer approved', 'SELECT pg_temp.add_a_rupee(5)', 'WA007 wallet e0420000-0000-0000-0000-000000000005: the papers');
    RAISE NOTICE 'ok: money moves only while papers are approved and the visa runs';

    FOREACH mark IN ARRAY ARRAY['frozen_by_holder_at', 'frozen_by_staff_at'] LOOP
        PERFORM pg_temp.must_accept(format(freezing, mark || $q$ = '2026-03-01T08:30:00Z'$q$));
        PERFORM pg_temp.must_refuse('money of a frozen wallet', 'SELECT pg_temp.add_a_rupee(3)', 'WA007 wallet e0420000-0000-0000-0000-000000000003 is frozen');
        PERFORM pg_temp.must_accept(format(freezing, mark || ' = NULL'));
        PERFORM pg_temp.must_accept('SELECT pg_temp.add_a_rupee(3)');
    END LOOP;
    RAISE NOTICE 'ok: no money moves while a wallet is frozen, whoever froze it';

    INSERT INTO wallet.wallet (wallet_id, holder_name, opened_at) VALUES (pg_temp.id(6), 'Test visitor 0006', '2026-03-01T06:30:00Z');
    INSERT INTO wallet.balance (wallet_id, asset_key, issuer, amount, movement_count, row_version) VALUES (pg_temp.id(6), 'INR', 'sandbox-wallet-issuer', 0, 0, 1);
    PERFORM pg_temp.must_accept('SELECT pg_temp.add_a_rupee(6)');
    RAISE NOTICE 'ok: a test wallet that was opened with one press has nobody to ask';
END $$;

-- The history -----------------------------------------------------------------------------------

DO $$
DECLARE
    bad TEXT;
BEGIN
    PERFORM pg_temp.must_refuse('the history of no wallet', $q$SELECT pg_temp.act(1, 9, 'SIGNED_UP')$q$, 'holder_action_wallet_id_fkey');
    PERFORM pg_temp.must_refuse('an entry before the first', $q$SELECT pg_temp.act(0, 6, 'SIGNED_UP')$q$, 'holder_action_sequence_check');
    PERFORM pg_temp.must_accept($q$SELECT pg_temp.act(1, 6, 'SIGNED_UP')$q$);
    PERFORM pg_temp.must_refuse('two entries with one number', $q$SELECT pg_temp.act(1, 6, 'FROZEN')$q$, 'holder_action_pkey');

    -- Each of them: what the person does, what staff do, and what is about papers.
    PERFORM pg_temp.must_accept($q$
        SELECT pg_temp.act(2, 6, 'PAPERS_NOT_ACCEPTED'); SELECT pg_temp.act(3, 6, 'PAPERS_SENT', p_check => 999);
        SELECT pg_temp.act(4, 6, 'PAPERS_APPROVED', 'asha', 'Yes', 999); SELECT pg_temp.act(5, 6, 'PAPERS_REJECTED', 'asha', repeat('x', 2000), 999);
        SELECT pg_temp.act(6, 6, 'APPROVAL_REVOKED', 'asha', 'Yes', 999); SELECT pg_temp.act(7, 6, 'FROZEN'); SELECT pg_temp.act(8, 6, 'FREEZE_LIFTED');
        SELECT pg_temp.act(9, 6, 'FROZEN', 'asha', 'Yes'); SELECT pg_temp.act(10, 6, 'FREEZE_LIFTED', 'asha', 'Yes')$q$);
    FOREACH bad IN ARRAY ARRAY[
        $q$'DANCED'$q$, $q$'SIGNED_UP', 'asha', 'Yes'$q$, $q$'SIGNED_UP', p_check => 999$q$, $q$'PAPERS_NOT_ACCEPTED', 'asha', 'Yes'$q$, $q$'PAPERS_NOT_ACCEPTED', p_check => 999$q$,
        $q$'PAPERS_SENT'$q$, $q$'PAPERS_SENT', 'asha', 'Yes', 999$q$, $q$'PAPERS_APPROVED', p_check => 999$q$, $q$'PAPERS_APPROVED', 'asha', 'Yes'$q$,
        $q$'PAPERS_REJECTED', p_check => 999$q$, $q$'PAPERS_REJECTED', 'asha', 'Yes'$q$, $q$'APPROVAL_REVOKED', p_check => 999$q$, $q$'APPROVAL_REVOKED', 'asha', 'Yes'$q$,
        $q$'FROZEN', p_check => 999$q$, $q$'FROZEN', 'asha', 'Yes', 999$q$, $q$'FREEZE_LIFTED', p_check => 999$q$] LOOP
        PERFORM pg_temp.must_refuse('the entry ' || bad, format('SELECT pg_temp.act(11, 6, %s)', bad), 'ck_holder_action_who');
    END LOOP;
    PERFORM pg_temp.must_refuse('staff who do not say why', $q$SELECT pg_temp.act(11, 6, 'FROZEN', 'asha')$q$, 'ck_holder_action_reason');
    PERFORM pg_temp.must_refuse('a reason of nobody', $q$SELECT pg_temp.act(11, 6, 'FROZEN', p_reason => 'Yes')$q$, 'ck_holder_action_reason');
    PERFORM pg_temp.must_refuse('an empty name', $q$SELECT pg_temp.act(11, 6, 'FROZEN', ' ', 'Yes')$q$, 'holder_action_reviewer_check');
    PERFORM pg_temp.must_refuse('an empty reason', $q$SELECT pg_temp.act(11, 6, 'FROZEN', 'asha', ' ')$q$, 'holder_action_reason_check');
    PERFORM pg_temp.must_refuse('a reason that is too long', $q$SELECT pg_temp.act(11, 6, 'FROZEN', 'asha', repeat('x', 2001))$q$, 'holder_action_reason_check');
    RAISE NOTICE 'ok: the history says who did what, and staff always say why';

    PERFORM pg_temp.must_refuse('an entry changed', $q$UPDATE wallet.holder_action SET reason = 'Other' WHERE reviewer IS NOT NULL$q$, 'LG003 wallet.holder_action is');
    PERFORM pg_temp.must_refuse('an entry deleted', 'DELETE FROM wallet.holder_action', 'LG003 wallet.holder_action is');
    PERFORM pg_temp.must_refuse('the history emptied', 'TRUNCATE wallet.holder_action', 'LG003 wallet.holder_action is');
    PERFORM pg_temp.must_refuse('papers deleted', 'DELETE FROM wallet.person_check', 'LG003 wallet.person_check is');
    PERFORM pg_temp.must_refuse('all papers deleted', 'TRUNCATE wallet.person_check', 'LG003 wallet.person_check is');
    RAISE NOTICE 'ok: neither the history nor the papers disappear by mistake';
END $$;

ROLLBACK;
