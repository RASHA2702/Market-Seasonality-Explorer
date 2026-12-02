-- Constraint tests for 019_payout_destinations. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/019_payout_destination_constraints.sql

BEGIN;

INSERT INTO gateway.api_client (client_id, display_name, key_sha256, role)
VALUES ('merchant-019', 'Test merchant', repeat('9', 64), 'MERCHANT');
INSERT INTO gateway.merchant_payouts (client_id) VALUES ('merchant-019');
-- Two more merchants: one with payout settings of its own, one without.
INSERT INTO gateway.api_client (client_id, display_name, key_sha256, role) VALUES
    ('merchant-019b', 'Second merchant', repeat('b', 64), 'MERCHANT'),
    ('merchant-019c', 'Third merchant', repeat('c', 64), 'MERCHANT');
INSERT INTO gateway.merchant_payouts (client_id) VALUES ('merchant-019b');

CREATE FUNCTION pg_temp.new_destination(
    destination_id UUID,
    kind TEXT DEFAULT 'BANK_ACCOUNT',
    status TEXT DEFAULT 'UNDER_REVIEW',
    risk TEXT DEFAULT 'LOW',
    name_match TEXT DEFAULT 'DIFFERENT',
    display TEXT DEFAULT 'Test Bank XXXX0001',
    provider TEXT DEFAULT 'test-partner',
    reference TEXT DEFAULT 'bnf_0001',
    holder_name TEXT DEFAULT 'Unrelated Holder Traders',
    label TEXT DEFAULT NULL,
    usable_from TIMESTAMPTZ DEFAULT '2026-11-26T00:00:00Z') RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.payout_destination (
        destination_id, client_id, kind, provider, reference, display, holder_name, name_match, risk, label, status,
        registered_at, usable_from)
    VALUES (destination_id, 'merchant-019', kind, provider, reference, display, holder_name, name_match, risk, label, status,
            '2026-11-25T00:00:00Z', usable_from)
$$;

SELECT pg_temp.new_destination('d0000000-0000-0000-0000-000000000001', status => 'APPROVED', name_match => 'MATCHED', reference => 'bnf_a');
SELECT pg_temp.new_destination('d0000000-0000-0000-0000-000000000002', risk => 'BLOCKED', reference => 'bnf_b');
SELECT pg_temp.new_destination('d0000000-0000-0000-0000-000000000003', kind => 'UPI_ADDRESS', status => 'DISABLED', display => 't***@testbank', reference => 'bnf_c');

DO $$
BEGIN
    BEGIN
        PERFORM pg_temp.new_destination('d0000000-0000-0000-0000-000000000010', kind => 'CASH');
        RAISE EXCEPTION 'FAILED: a destination of an unknown kind was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a destination is a bank account or a UPI address';
    END;

    BEGIN
        PERFORM pg_temp.new_destination('d0000000-0000-0000-0000-000000000011', status => 'PAID');
        RAISE EXCEPTION 'FAILED: a destination with an unknown status was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a destination has one of the known statuses';
    END;

    BEGIN
        PERFORM pg_temp.new_destination('d0000000-0000-0000-0000-000000000012', risk => 'FINE');
        RAISE EXCEPTION 'FAILED: an unknown risk was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a destination''s risk is low, high or blocked';
    END;

    BEGIN
        PERFORM pg_temp.new_destination('d0000000-0000-0000-0000-000000000013', name_match => 'SAME');
        RAISE EXCEPTION 'FAILED: an unknown name comparison was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a name matches, is similar or is different';
    END;

    -- A masked form never holds more than four digits in a row: a whole account number cannot be stored by mistake.
    BEGIN
        PERFORM pg_temp.new_destination('d0000000-0000-0000-0000-000000000014', display => 'Test Bank 123456789012');
        RAISE EXCEPTION 'FAILED: a whole account number was stored as the masked form';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: the masked form never holds more than four digits in a row';
    END;
    BEGIN
        PERFORM pg_temp.new_destination('d0000000-0000-0000-0000-000000000022', display => 'Test Bank 12345');
        RAISE EXCEPTION 'FAILED: five digits in a row were stored in the masked form';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: even five digits in a row are refused in the masked form';
    END;
    PERFORM pg_temp.new_destination('d0000000-0000-0000-0000-000000000015', display => 'Test Bank XXXX1234 and 4321', reference => 'bnf_d');

    BEGIN
        PERFORM pg_temp.new_destination('d0000000-0000-0000-0000-000000000016', display => ' ');
        RAISE EXCEPTION 'FAILED: a destination with nothing to show was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a destination has something to show';
    END;

    BEGIN
        PERFORM pg_temp.new_destination('d0000000-0000-0000-0000-000000000017', provider => ' ');
        RAISE EXCEPTION 'FAILED: a destination without its partner was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a destination names its payout partner';
    END;

    BEGIN
        PERFORM pg_temp.new_destination('d0000000-0000-0000-0000-000000000018', reference => '');
        RAISE EXCEPTION 'FAILED: a destination without the partner''s reference was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a destination carries the partner''s reference';
    END;

    BEGIN
        PERFORM pg_temp.new_destination('d0000000-0000-0000-0000-000000000019', holder_name => ' ');
        RAISE EXCEPTION 'FAILED: a destination without the holder''s name was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a destination carries the name the bank holds';
    END;

    BEGIN
        PERFORM pg_temp.new_destination('d0000000-0000-0000-0000-000000000020', label => repeat('x', 101));
        RAISE EXCEPTION 'FAILED: a label over 100 characters was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a label has at most 100 characters';
    END;

    BEGIN
        PERFORM pg_temp.new_destination('d0000000-0000-0000-0000-000000000021', usable_from => '2026-11-24T00:00:00Z');
        RAISE EXCEPTION 'FAILED: a destination usable before it was registered was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a destination is never usable before it is registered';
    END;

    BEGIN
        UPDATE gateway.payout_destination SET status = 'APPROVED' WHERE destination_id = 'd0000000-0000-0000-0000-000000000002';
        RAISE EXCEPTION 'FAILED: a blocked destination was approved';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a destination whose holder is blocked can never be approved';
    END;

    BEGIN
        UPDATE gateway.payout_destination SET reference = 'bnf_other' WHERE destination_id = 'd0000000-0000-0000-0000-000000000001';
        RAISE EXCEPTION 'FAILED: a checked destination''s reference was changed';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: what was checked about a destination never changes';
    END;

    BEGIN
        UPDATE gateway.payout_destination SET holder_name = 'Someone Else' WHERE destination_id = 'd0000000-0000-0000-0000-000000000001';
        RAISE EXCEPTION 'FAILED: the holder''s name was edited';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: the holder''s name is never edited';
    END;

    BEGIN
        UPDATE gateway.payout_destination SET status = 'APPROVED' WHERE destination_id = 'd0000000-0000-0000-0000-000000000003';
        RAISE EXCEPTION 'FAILED: a disabled destination was reopened';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: a closed destination stays closed';
    END;

    BEGIN
        UPDATE gateway.payout_destination SET status = 'UNDER_REVIEW' WHERE destination_id = 'd0000000-0000-0000-0000-000000000001';
        RAISE EXCEPTION 'FAILED: an approved destination went back under review';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: an approved destination can only be disabled';
    END;

    -- Each thing that was checked is protected on its own: none of them can be edited afterwards.
    DECLARE
        edits TEXT[][] := ARRAY[
            ['kind', 'UPI_ADDRESS'], ['provider', 'other-partner'], ['display', 'Other XXXX9999'], ['name_match', 'SIMILAR'],
            ['risk', 'HIGH'], ['label', 'edited'], ['registered_at', '2026-11-20T00:00:00Z'], ['usable_from', '2026-12-30T00:00:00Z'],
            ['client_id', 'merchant-019b']];
        edit TEXT[];
        refused BOOLEAN;
    BEGIN
        FOREACH edit SLICE 1 IN ARRAY edits LOOP
            refused := FALSE;
            BEGIN
                EXECUTE format('UPDATE gateway.payout_destination SET %I = %L WHERE destination_id = %L',
                               edit[1], edit[2], 'd0000000-0000-0000-0000-000000000001');
            EXCEPTION WHEN SQLSTATE 'LG004' THEN
                refused := TRUE;
            END;
            IF NOT refused THEN
                RAISE EXCEPTION 'FAILED: the % of a checked destination was edited', edit[1];
            END IF;
        END LOOP;
        RAISE NOTICE 'ok: nothing that was checked about a destination can be edited';
    END;

    UPDATE gateway.payout_destination SET retired_at = '2026-12-01T00:00:00Z' WHERE destination_id = 'd0000000-0000-0000-0000-000000000001';
    RAISE NOTICE 'ok: the retirement time can be set';

    BEGIN
        DELETE FROM gateway.payout_destination WHERE destination_id = 'd0000000-0000-0000-0000-000000000001';
        RAISE EXCEPTION 'FAILED: a payout destination was deleted';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        RAISE NOTICE 'ok: payout destinations are never deleted';
    END;

    -- Each table's own protection is tried alone: the other's is switched off inside the attempt, which is undone either way. So
    -- is the reference from payments paid in rupees (migration 020), which would otherwise refuse the truncation before it starts.
    BEGIN
        ALTER TABLE gateway.payout_destination_action DISABLE TRIGGER payout_destination_action_no_truncate;
        ALTER TABLE gateway.crypto_payment DROP CONSTRAINT fk_crypto_payment_payout_destination;
        TRUNCATE gateway.payout_destination, gateway.payout_destination_action;
        RAISE EXCEPTION 'FAILED: the payout destinations were truncated';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        RAISE NOTICE 'ok: payout destinations are never truncated';
    END;

    BEGIN
        ALTER TABLE gateway.payout_destination DISABLE TRIGGER payout_destination_no_truncate;
        ALTER TABLE gateway.crypto_payment DROP CONSTRAINT fk_crypto_payment_payout_destination;
        TRUNCATE gateway.payout_destination, gateway.payout_destination_action;
        RAISE EXCEPTION 'FAILED: the history of the payout destinations was truncated';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        RAISE NOTICE 'ok: the history of payout destinations is never truncated, whatever else is switched off';
    END;

    BEGIN
        INSERT INTO gateway.payout_destination_action (destination_id, sequence, action, actor, reason, occurred_at)
        VALUES ('d0000000-0000-0000-0000-000000000002', 1, 'REJECTED', 'officer', NULL, now());
        RAISE EXCEPTION 'FAILED: a review decision without a reason was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: review decisions always carry a reason';
    END;

    INSERT INTO gateway.payout_destination_action (destination_id, sequence, action, actor, reason, occurred_at)
    VALUES ('d0000000-0000-0000-0000-000000000002', 1, 'REGISTERED', 'merchant-019', NULL, now());

    BEGIN
        INSERT INTO gateway.payout_destination_action (destination_id, sequence, action, actor, reason, occurred_at)
        VALUES ('d0000000-0000-0000-0000-000000000002', 0, 'DISABLED', 'officer', NULL, now());
        RAISE EXCEPTION 'FAILED: a history entry numbered zero was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: history is numbered from one';
    END;

    BEGIN
        INSERT INTO gateway.payout_destination_action (destination_id, sequence, action, actor, reason, occurred_at)
        VALUES ('d0000000-0000-0000-0000-000000000002', 2, 'FROZEN', 'officer', NULL, now());
        RAISE EXCEPTION 'FAILED: an unknown action was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a history entry is a registration, an approval, a rejection or a withdrawal';
    END;

    BEGIN
        INSERT INTO gateway.payout_destination_action (destination_id, sequence, action, actor, reason, occurred_at)
        VALUES ('d0000000-0000-0000-0000-000000000002', 2, 'DISABLED', ' ', NULL, now());
        RAISE EXCEPTION 'FAILED: a history entry without an actor was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a history entry says who';
    END;

    BEGIN
        INSERT INTO gateway.payout_destination_action (destination_id, sequence, action, actor, reason, occurred_at)
        VALUES ('d0000000-0000-0000-0000-000000000002', 2, 'DISABLED', 'officer', repeat('x', 2001), now());
        RAISE EXCEPTION 'FAILED: a reason over 2,000 characters was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a reason has at most 2,000 characters';
    END;

    BEGIN
        INSERT INTO gateway.payout_destination_action (destination_id, sequence, action, actor, reason, occurred_at)
        VALUES ('d0000000-0000-0000-0000-000000000099', 1, 'REGISTERED', 'officer', NULL, now());
        RAISE EXCEPTION 'FAILED: history for a destination that does not exist was accepted';
    EXCEPTION WHEN foreign_key_violation THEN
        RAISE NOTICE 'ok: history belongs to a destination';
    END;

    BEGIN
        UPDATE gateway.payout_destination_action SET reason = 'edited' WHERE destination_id = 'd0000000-0000-0000-0000-000000000002';
        RAISE EXCEPTION 'FAILED: a destination''s history was rewritten';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        RAISE NOTICE 'ok: history cannot be changed';
    END;

    BEGIN
        DELETE FROM gateway.payout_destination_action WHERE destination_id = 'd0000000-0000-0000-0000-000000000002';
        RAISE EXCEPTION 'FAILED: a destination''s history was deleted';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        RAISE NOTICE 'ok: history cannot be deleted';
    END;

    BEGIN
        TRUNCATE gateway.payout_destination_action;
        RAISE EXCEPTION 'FAILED: the history was truncated';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        RAISE NOTICE 'ok: history cannot be truncated';
    END;

    BEGIN
        INSERT INTO gateway.merchant_payouts (client_id) VALUES ('nobody');
        RAISE EXCEPTION 'FAILED: destinations were kept for a merchant that does not exist';
    EXCEPTION WHEN foreign_key_violation THEN
        RAISE NOTICE 'ok: destinations belong to a merchant';
    END;

    BEGIN
        INSERT INTO gateway.merchant_payouts (client_id, row_version) VALUES ('merchant-019c', -1);
        RAISE EXCEPTION 'FAILED: a negative version was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a version is never negative';
    END;

    BEGIN
        INSERT INTO gateway.payout_destination (
            destination_id, client_id, kind, provider, reference, display, holder_name, name_match, risk, status, registered_at, usable_from)
        VALUES ('d0000000-0000-0000-0000-000000000031', 'merchant-019c', 'BANK_ACCOUNT', 'p', 'r', 'Test XXXX0001', 'h', 'MATCHED', 'LOW',
                'UNDER_REVIEW', '2026-11-25T00:00:00Z', '2026-11-26T00:00:00Z');
        RAISE EXCEPTION 'FAILED: a destination for a merchant with no payout settings was accepted';
    EXCEPTION WHEN foreign_key_violation THEN
        RAISE NOTICE 'ok: a destination belongs to a merchant''s payout settings';
    END;
END $$;

ROLLBACK;
