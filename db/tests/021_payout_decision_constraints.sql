-- Constraint tests for 021_payout_decisions. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/021_payout_decision_constraints.sql

BEGIN;
SET CONSTRAINTS ALL IMMEDIATE;

INSERT INTO gateway.asset (asset_key, kind, code, network, scale, network_fee_asset_key, name) VALUES
    ('INR', 'FIAT', 'INR', NULL, 2, NULL, 'Indian Rupee'),
    ('USD', 'FIAT', 'USD', NULL, 2, NULL, 'US Dollar'),
    ('ETH@ethereum', 'CRYPTO', 'ETH', 'ethereum', 18, 'ETH@ethereum', 'Ether'),
    ('USDC@ethereum', 'CRYPTO', 'USDC', 'ethereum', 6, 'ETH@ethereum', 'USD Coin on Ethereum')
ON CONFLICT (asset_key) DO NOTHING;
INSERT INTO gateway.api_client (client_id, display_name, key_sha256, role) VALUES
    ('merchant-021', 'Rupee merchant', repeat('4', 64), 'MERCHANT'),
    ('merchant-021b', 'Another merchant', repeat('5', 64), 'MERCHANT');
INSERT INTO gateway.merchant_payouts (client_id) VALUES ('merchant-021'), ('merchant-021b');

-- The merchant's bank accounts (two approved, one disabled), its UPI address, and another merchant's bank account.
CREATE FUNCTION pg_temp.destination(destination_id UUID, client_id TEXT, kind TEXT, status TEXT, reference TEXT, display TEXT) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.payout_destination (
        destination_id, client_id, kind, provider, reference, display, holder_name, name_match, risk, status, registered_at, usable_from)
    VALUES (destination_id, client_id, kind, 'test-partner', reference, display, 'Rupee merchant', 'MATCHED', 'LOW', status,
            '2026-11-25T00:00:00Z', '2026-11-26T00:00:00Z')
$$;
SELECT pg_temp.destination('d0210000-0000-0000-0000-000000000001', 'merchant-021', 'BANK_ACCOUNT', 'APPROVED', 'bnf_021a', 'Test Bank XXXX0001');
SELECT pg_temp.destination('d0210000-0000-0000-0000-000000000002', 'merchant-021', 'BANK_ACCOUNT', 'APPROVED', 'bnf_021b', 'Test Bank XXXX0007');
SELECT pg_temp.destination('d0210000-0000-0000-0000-000000000003', 'merchant-021', 'UPI_ADDRESS', 'APPROVED', 'bnf_021c', 't***@testbank');
SELECT pg_temp.destination('d0210000-0000-0000-0000-000000000004', 'merchant-021', 'BANK_ACCOUNT', 'DISABLED', 'bnf_021d', 'Test Bank XXXX0002');
SELECT pg_temp.destination('d0210000-0000-0000-0000-000000000005', 'merchant-021b', 'BANK_ACCOUNT', 'APPROVED', 'bnf_021e', 'Test Bank XXXX0003');
SELECT pg_temp.destination('d0210000-0000-0000-0000-000000000006', 'merchant-021', 'BANK_ACCOUNT', 'UNDER_REVIEW', 'bnf_021f', 'Test Bank XXXX0004');
SELECT pg_temp.destination('d0210000-0000-0000-0000-000000000007', 'merchant-021', 'BANK_ACCOUNT', 'REJECTED', 'bnf_021g', 'Test Bank XXXX0005');

-- A payment of 10,000 rupees paid out by IMPS to the first bank account, sold, in the given state.
CREATE FUNCTION pg_temp.payment(payment_id UUID, status TEXT) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.crypto_payment (
        payment_id, client_id, customer_id, merchant_address, status,
        price_asset_key, price_amount, pay_asset_key, pay_amount, market_rate,
        settlement_kind, service_fee, gst_amount, network_fee, settlement_amount, spread, payout_fee, payout_rail, payout_destination_id,
        pivot_amount, pivot_asset_key, price_path, pricing_policy_version, quote_created_at, pay_by,
        sale_provider, sale_execution_id, sale_proceeds, sale_rate, sold_at, created_at, updated_at)
    VALUES (
        payment_id, 'merchant-021', 'cust_verified', '', status,
        'INR', 10000, 'USDC@ethereum', 118, 0.0118,
        'RUPEES', 150, 27, 0, 9768, 50, 5, 'IMPS', 'd0210000-0000-0000-0000-000000000001',
        118, 'USD', '[]', 'test', '2026-12-02T10:00:00Z', '2026-12-02T10:30:00Z',
        CASE WHEN status IN ('SOLD', 'PAYOUT_INITIATED', 'PAYOUT_FAILED', 'COMPLETED') THEN 'test-exchange' END,
        CASE WHEN status IN ('SOLD', 'PAYOUT_INITIATED', 'PAYOUT_FAILED', 'COMPLETED') THEN 'sale_' || payment_id END,
        CASE WHEN status IN ('SOLD', 'PAYOUT_INITIATED', 'PAYOUT_FAILED', 'COMPLETED') THEN 9990 END,
        CASE WHEN status IN ('SOLD', 'PAYOUT_INITIATED', 'PAYOUT_FAILED', 'COMPLETED') THEN 84.66 END,
        CASE WHEN status IN ('SOLD', 'PAYOUT_INITIATED', 'PAYOUT_FAILED', 'COMPLETED') THEN '2026-12-02T10:05:00Z'::timestamptz END,
        '2026-12-02T10:00:00Z', '2026-12-02T10:00:00Z')
$$;

CREATE FUNCTION pg_temp.redirect(payment_id UUID, destination UUID, status TEXT DEFAULT 'PAYOUT_INITIATED') RETURNS VOID LANGUAGE sql AS $$
    UPDATE gateway.crypto_payment SET payout_destination_id = destination, status = redirect.status, updated_at = '2026-12-02T11:00:00Z'
     WHERE crypto_payment.payment_id = redirect.payment_id
$$;

SELECT pg_temp.payment('a2100000-0000-0000-0000-000000000001', 'PAYOUT_FAILED');
SELECT pg_temp.payment('a2100000-0000-0000-0000-000000000002', 'SOLD');

DO $$
BEGIN
    -- ---- the new decisions are review actions like the others ----
    INSERT INTO gateway.crypto_payment_review_action (payment_id, sequence, action, reviewer, reason, report_reference, occurred_at) VALUES
        ('a2100000-0000-0000-0000-000000000001', 1, 'RETRY_PAYOUT', 'officer', 'The merchant mended its account.', NULL, '2026-12-02T10:40:00Z'),
        ('a2100000-0000-0000-0000-000000000001', 2, 'REDIRECT_PAYOUT', 'officer', 'The account was closed.', NULL, '2026-12-02T10:50:00Z');
    RAISE NOTICE 'ok: sending a payout again and sending it elsewhere are recorded as review actions';

    INSERT INTO gateway.crypto_payment_review_action (payment_id, sequence, action, reviewer, reason, report_reference, occurred_at) VALUES
        ('a2100000-0000-0000-0000-000000000002', 1, 'APPROVE', 'officer', 'Checked the wallet.', NULL, '2026-12-02T10:40:00Z'),
        ('a2100000-0000-0000-0000-000000000002', 2, 'REJECT', 'officer', 'Checked again.', NULL, '2026-12-02T10:41:00Z'),
        ('a2100000-0000-0000-0000-000000000002', 3, 'FREEZE_AND_REPORT', 'officer', 'Reported.', 'STR-1', '2026-12-02T10:42:00Z'),
        ('a2100000-0000-0000-0000-000000000002', 4, 'RELEASE_FOR_REFUND', 'officer', 'Released.', NULL, '2026-12-02T10:43:00Z');
    RAISE NOTICE 'ok: the review actions there were before are still recorded';

    BEGIN
        INSERT INTO gateway.crypto_payment_review_action (payment_id, sequence, action, reviewer, reason, report_reference, occurred_at)
        VALUES ('a2100000-0000-0000-0000-000000000001', 3, 'PAY_IN_CASH', 'officer', 'No.', NULL, '2026-12-02T10:55:00Z');
        RAISE EXCEPTION 'FAILED: an unknown review action was recorded';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a review action is one of the known ones';
    END;

    BEGIN
        INSERT INTO gateway.crypto_payment_review_action (payment_id, sequence, action, reviewer, reason, report_reference, occurred_at)
        VALUES ('a2100000-0000-0000-0000-000000000001', 3, 'RETRY_PAYOUT', 'officer', 'Again.', 'STR-1', '2026-12-02T10:55:00Z');
        RAISE EXCEPTION 'FAILED: a report reference came with a payout decision';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: only freezing crypto carries a report reference';
    END;

    BEGIN
        INSERT INTO gateway.crypto_payment_review_action (payment_id, sequence, action, reviewer, reason, report_reference, occurred_at)
        VALUES ('a2100000-0000-0000-0000-000000000001', 3, 'REDIRECT_PAYOUT', 'officer', ' ', NULL, '2026-12-02T10:55:00Z');
        RAISE EXCEPTION 'FAILED: a payout decision without a reason was recorded';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payout decision always says why';
    END;

    -- ---- where the payout goes changes only while it waits for a person, and only to the right kind of approved destination ----
    PERFORM pg_temp.redirect('a2100000-0000-0000-0000-000000000001', 'd0210000-0000-0000-0000-000000000002');
    RAISE NOTICE 'ok: a failed payout is sent to another approved bank account of the merchant';

    PERFORM pg_temp.redirect('a2100000-0000-0000-0000-000000000002', 'd0210000-0000-0000-0000-000000000002');
    RAISE NOTICE 'ok: a sold payment whose account was withdrawn is sent to another approved bank account of the merchant';

    PERFORM pg_temp.payment('a2100000-0000-0000-0000-000000000003', 'PAYOUT_FAILED');
    BEGIN
        PERFORM pg_temp.redirect('a2100000-0000-0000-0000-000000000003', 'd0210000-0000-0000-0000-000000000003');
        RAISE EXCEPTION 'FAILED: a bank transfer was sent to a UPI address';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: a payout is sent only to a destination of the kind its network pays into';
    END;

    DECLARE
        destination UUID;
    BEGIN
        FOREACH destination IN ARRAY ARRAY['d0210000-0000-0000-0000-000000000004', 'd0210000-0000-0000-0000-000000000006',
                                           'd0210000-0000-0000-0000-000000000007']::uuid[]
        LOOP
            BEGIN
                PERFORM pg_temp.redirect('a2100000-0000-0000-0000-000000000003', destination);
                RAISE EXCEPTION 'FAILED: a payout was sent to destination %, which is not approved', destination;
            EXCEPTION WHEN SQLSTATE 'LG004' THEN
                NULL;
            END;
        END LOOP;
        RAISE NOTICE 'ok: a payout is sent only to an approved destination, not a disabled, rejected or unreviewed one';
    END;

    BEGIN
        PERFORM pg_temp.redirect('a2100000-0000-0000-0000-000000000003', 'd0210000-0000-0000-0000-000000000005');
        RAISE EXCEPTION 'FAILED: a payout was sent to another merchant''s account';
    EXCEPTION WHEN foreign_key_violation THEN
        RAISE NOTICE 'ok: a payout is sent only to its own merchant''s destination';
    END;

    BEGIN
        PERFORM pg_temp.redirect('a2100000-0000-0000-0000-000000000003', NULL, status => 'PAYOUT_FAILED');
        RAISE EXCEPTION 'FAILED: a payment paid in rupees lost its destination';
    EXCEPTION WHEN SQLSTATE 'LG004' OR check_violation THEN
        RAISE NOTICE 'ok: a payment paid in rupees always has somewhere to be paid';
    END;

    PERFORM pg_temp.payment('a2100000-0000-0000-0000-000000000004', 'PAYOUT_INITIATED');
    PERFORM pg_temp.payment('a2100000-0000-0000-0000-000000000005', 'COMPLETED');
    PERFORM pg_temp.payment('a2100000-0000-0000-0000-000000000006', 'AWAITING_DEPOSIT');
    PERFORM pg_temp.payment('a2100000-0000-0000-0000-000000000007', 'READY_TO_SETTLE');
    DECLARE
        payment UUID;
    BEGIN
        FOREACH payment IN ARRAY ARRAY['a2100000-0000-0000-0000-000000000004', 'a2100000-0000-0000-0000-000000000005',
                                       'a2100000-0000-0000-0000-000000000006', 'a2100000-0000-0000-0000-000000000007']::uuid[]
        LOOP
            BEGIN
                UPDATE gateway.crypto_payment SET payout_destination_id = 'd0210000-0000-0000-0000-000000000002' WHERE payment_id = payment;
                RAISE EXCEPTION 'FAILED: the payout of payment % was sent elsewhere while not waiting for a person', payment;
            EXCEPTION WHEN SQLSTATE 'LG004' THEN
                NULL;
            END;
        END LOOP;
        RAISE NOTICE 'ok: a payout on its way, a completed payment, one not yet paid and one not yet sold keep their destination';
    END;

    -- Everything else in the quote stays fixed, also when the destination changes rightly in the same update.
    BEGIN
        UPDATE gateway.crypto_payment SET payout_destination_id = 'd0210000-0000-0000-0000-000000000001', settlement_amount = 9769, spread = 49
         WHERE payment_id = 'a2100000-0000-0000-0000-000000000003';
        RAISE EXCEPTION 'FAILED: the merchant''s share changed along with a redirect';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: sending a payout elsewhere changes nothing else in the quote';
    END;

    -- A recorded sale still cannot change.
    BEGIN
        UPDATE gateway.crypto_payment SET sale_proceeds = 9991 WHERE payment_id = 'a2100000-0000-0000-0000-000000000003';
        RAISE EXCEPTION 'FAILED: a recorded sale was changed';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: a recorded sale still cannot change';
    END;
END $$;

ROLLBACK;
