-- Constraint tests for 023_risk_hold_refunds. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/023_risk_hold_refund_constraints.sql

BEGIN;
SET CONSTRAINTS ALL IMMEDIATE;

INSERT INTO gateway.asset (asset_key, kind, code, network, scale, network_fee_asset_key, name) VALUES
    ('INR', 'FIAT', 'INR', NULL, 2, NULL, 'Indian Rupee'),
    ('USD', 'FIAT', 'USD', NULL, 2, NULL, 'US Dollar'),
    ('ETH@ethereum', 'CRYPTO', 'ETH', 'ethereum', 18, 'ETH@ethereum', 'Ether'),
    ('USDC@ethereum', 'CRYPTO', 'USDC', 'ethereum', 6, 'ETH@ethereum', 'USD Coin on Ethereum')
ON CONFLICT (asset_key) DO NOTHING;
INSERT INTO gateway.api_client (client_id, display_name, key_sha256) VALUES ('client-023', 'Test client', repeat('3', 64));

-- An order (number n) held for review after its payment, with the screening's decisions given as (outcome, reasons) pairs.
CREATE FUNCTION pg_temp.held_order(n INT, decisions TEXT[][]) RETURNS UUID LANGUAGE plpgsql AS $$
DECLARE
    quote_id UUID := ('70000000-0000-0000-0023-' || lpad(n::text, 12, '0'))::uuid;
    order_id UUID := ('80000000-0000-0000-0023-' || lpad(n::text, 12, '0'))::uuid;
    i INT;
BEGIN
    INSERT INTO gateway.quote (
        quote_id, client_id, source_asset_key, source_amount, service_fee, net_source_amount,
        destination_asset_key, gross_destination_amount, network_fee, destination_amount,
        market_rate, customer_rate, pivot_asset_key, pivot_amount, price_path, pricing_policy_version, created_at, expires_at)
    VALUES (quote_id, 'client-023', 'INR', 20000, 300, 19700, 'USDC@ethereum', 231.2977, 1.5, 229.7977, 0.0118, 0.011741, 'USD', 236,
            '[]', 'test', '2026-11-24T12:00:00Z', '2026-11-24T12:01:00Z');
    INSERT INTO gateway.payment_order (
        order_id, client_id, customer_id, quote_id, destination_address, status, payment_deadline, created_at, updated_at)
    VALUES (order_id, 'client-023', 'cust_verified', quote_id, '0x1111111111111111111111111111111111111111', 'COMPLIANCE_REVIEW',
            '2026-11-24T12:15:00Z', '2026-11-24T12:00:30Z', '2026-11-24T12:02:00Z');
    INSERT INTO gateway.order_event (order_id, sequence, from_status, to_status, occurred_at, reason) VALUES
        (order_id, 1, NULL, 'AWAITING_FIAT_PAYMENT', '2026-11-24T12:00:30Z', 'ORDER_CREATED'),
        (order_id, 2, 'AWAITING_FIAT_PAYMENT', 'FIAT_RECEIVED', '2026-11-24T12:01:00Z', 'FIAT_CAPTURED'),
        (order_id, 3, 'FIAT_RECEIVED', 'COMPLIANCE_REVIEW', '2026-11-24T12:02:00Z', 'COMPLIANCE_REVIEW_REQUIRED');
    FOR i IN 1 .. coalesce(array_length(decisions, 1), 0) LOOP
        INSERT INTO gateway.compliance_decision (order_id, sequence, outcome, reasons, screener, decided_at)
        VALUES (order_id, i, decisions[i][1], decisions[i][2]::jsonb, 'test', '2026-11-24T12:02:00Z');
    END LOOP;
    RETURN order_id;
END $$;

CREATE FUNCTION pg_temp.refund(order_id UUID, report TEXT DEFAULT NULL) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.review_action (order_id, sequence, action, reviewer, reason, report_reference, occurred_at)
    VALUES (order_id, 1, 'REFUND_RISK_HOLD', 'officer', 'Looks like a stolen card.', report, '2026-11-24T12:30:00Z');
$$;

DO $$
DECLARE
    risk_only UUID := pg_temp.held_order(1, ARRAY[['APPROVED', '[]'], ['MANUAL_REVIEW', '["RISK_LARGE_PAYMENT", "RISK_AFTER_DECLINES"]']]);
    with_wallet UUID := pg_temp.held_order(2, ARRAY[['APPROVED', '[]'], ['MANUAL_REVIEW', '["WALLET_HIGH_RISK", "RISK_LARGE_PAYMENT"]']]);
    screening_only UUID := pg_temp.held_order(3, ARRAY[['APPROVED', '[]'], ['MANUAL_REVIEW', '["WALLET_HIGH_RISK"]']]);
    rejected_before UUID := pg_temp.held_order(4, ARRAY[['REJECTED', '["CUSTOMER_SANCTIONED"]'], ['MANUAL_REVIEW', '["RISK_LARGE_PAYMENT"]']]);
    never_held UUID := pg_temp.held_order(5, ARRAY[['APPROVED', '[]'], ['APPROVED', '["RISK_LARGE_PAYMENT"]']]);
    lower_case UUID := pg_temp.held_order(6, ARRAY[['MANUAL_REVIEW', '["risk_large_payment"]']]);
    other UUID;
BEGIN
    PERFORM pg_temp.refund(risk_only);
    INSERT INTO gateway.order_event (order_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (risk_only, 4, 'COMPLIANCE_REVIEW', 'REFUND_PENDING', '2026-11-24T12:30:00Z', 'REFUNDED_AFTER_RISK_REVIEW');
    RAISE NOTICE 'ok: a payment held by the risk rules alone is refunded straight from review';

    FOREACH other IN ARRAY ARRAY[with_wallet, screening_only, rejected_before, never_held, lower_case] LOOP
        BEGIN
            PERFORM pg_temp.refund(other);
            RAISE EXCEPTION 'FAILED: order % was refunded without a report', other;
        EXCEPTION WHEN SQLSTATE 'RV001' THEN
            NULL;
        END;
    END LOOP;
    RAISE NOTICE 'ok: a payment the screening held or rejected for its own reasons, or one never held, is not refunded this way';

    BEGIN
        PERFORM pg_temp.refund(pg_temp.held_order(7, ARRAY[['MANUAL_REVIEW', '["RISK_LARGE_PAYMENT"]']]), 'STR-1');
        RAISE EXCEPTION 'FAILED: a refund carried a report reference';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: only freezing carries a report reference';
    END;

    BEGIN
        INSERT INTO gateway.review_action (order_id, sequence, action, reviewer, reason, report_reference, occurred_at)
        VALUES (screening_only, 1, 'REFUND_EVERYTHING', 'officer', 'No.', NULL, '2026-11-24T12:30:00Z');
        RAISE EXCEPTION 'FAILED: an unknown review action was recorded';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a review action is one of the known ones';
    END;

    -- The other decisions are recorded as before, on any held order.
    INSERT INTO gateway.review_action (order_id, sequence, action, reviewer, reason, report_reference, occurred_at) VALUES
        (screening_only, 1, 'APPROVE', 'officer', 'Checked.', NULL, '2026-11-24T12:30:00Z'),
        (with_wallet, 1, 'REJECT', 'officer', 'Checked.', NULL, '2026-11-24T12:30:00Z'),
        (with_wallet, 2, 'FREEZE_AND_REPORT', 'officer', 'Reported.', 'STR-2', '2026-11-24T12:31:00Z'),
        (with_wallet, 3, 'RELEASE_FOR_REFUND', 'officer', 'Released.', NULL, '2026-11-24T12:32:00Z');
    RAISE NOTICE 'ok: approving, rejecting, freezing and releasing are recorded as before';

    BEGIN
        INSERT INTO gateway.order_event (order_id, sequence, from_status, to_status, occurred_at, reason)
        VALUES (screening_only, 4, 'COMPLIANCE_REVIEW', 'REFUNDED', '2026-11-24T12:30:00Z', 'STRAIGHT_TO_REFUNDED');
        RAISE EXCEPTION 'FAILED: a held order was marked refunded without its refund being sent';
    EXCEPTION WHEN foreign_key_violation THEN
        RAISE NOTICE 'ok: from review, the order goes to a pending refund, not straight to refunded';
    END;
END $$;

ROLLBACK;
