-- Constraint tests for 022_card_issuer_country. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/022_card_issuer_country_constraints.sql

BEGIN;

INSERT INTO gateway.asset (asset_key, kind, code, network, scale, network_fee_asset_key, name) VALUES
    ('INR', 'FIAT', 'INR', NULL, 2, NULL, 'Indian Rupee'),
    ('USD', 'FIAT', 'USD', NULL, 2, NULL, 'US Dollar'),
    ('ETH@ethereum', 'CRYPTO', 'ETH', 'ethereum', 18, 'ETH@ethereum', 'Ether'),
    ('USDC@ethereum', 'CRYPTO', 'USDC', 'ethereum', 6, 'ETH@ethereum', 'USD Coin on Ethereum')
ON CONFLICT (asset_key) DO NOTHING;
INSERT INTO gateway.api_client (client_id, display_name, key_sha256) VALUES ('client-022', 'Test client', repeat('2', 64));
INSERT INTO gateway.quote (
    quote_id, client_id, source_asset_key, source_amount, service_fee, net_source_amount,
    destination_asset_key, gross_destination_amount, network_fee, destination_amount,
    market_rate, customer_rate, pivot_asset_key, pivot_amount, price_path, pricing_policy_version, created_at, expires_at)
VALUES ('70000000-0000-0000-0000-000000000022', 'client-022', 'INR', 10000, 150, 9850,
        'USDC@ethereum', 115.64885, 1.5, 114.14885, 0.0118, 0.011741, 'USD', 118, '[]', 'test',
        '2026-11-24T12:00:00Z', '2026-11-24T12:01:00Z');
INSERT INTO gateway.payment_order (
    order_id, client_id, customer_id, quote_id, destination_address, status, payment_deadline, created_at, updated_at)
VALUES ('80000000-0000-0000-0000-000000000022', 'client-022', 'cust_verified', '70000000-0000-0000-0000-000000000022',
        '0x1111111111111111111111111111111111111111', 'AWAITING_FIAT_PAYMENT', '2026-11-24T12:15:00Z',
        '2026-11-24T12:00:00Z', '2026-11-24T12:00:00Z');
INSERT INTO gateway.order_event (order_id, sequence, from_status, to_status, occurred_at, reason)
VALUES ('80000000-0000-0000-0000-000000000022', 1, NULL, 'AWAITING_FIAT_PAYMENT', '2026-11-24T12:00:00Z', 'ORDER_CREATED');

-- A card attempt (number n), started, issued in the given country.
CREATE FUNCTION pg_temp.card_attempt(n INT, country TEXT) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.payment_attempt (
        attempt_id, order_id, client_id, method, amount_asset_key, amount, status, instrument_label, instrument_brand, instrument_last4,
        instrument_issuer_country, created_at, updated_at, expires_at, row_version)
    VALUES (('a0220000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid, '80000000-0000-0000-0000-000000000022', 'client-022', 'CARD',
            'INR', 10000, 'STARTED', 'Visa ····0000', 'Visa', '0000', country,
            '2026-11-24T12:01:00Z', '2026-11-24T12:01:00Z', '2026-11-24T12:11:00Z', 1);
    INSERT INTO gateway.payment_attempt_event (attempt_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES (('a0220000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid, 1, NULL, 'STARTED', '2026-11-24T12:01:00Z', 'ATTEMPT_STARTED');
$$;

SELECT pg_temp.card_attempt(1, 'GB');
SELECT pg_temp.card_attempt(2, NULL);

-- Fixtures are consistent, so checking the history at commit passes for them.
SET CONSTRAINTS gateway.payment_attempt_matches_history IMMEDIATE;
SET CONSTRAINTS gateway.payment_attempt_matches_history DEFERRED;

DO $$
BEGIN
    IF (SELECT array_agg(instrument_issuer_country ORDER BY attempt_id) FROM gateway.payment_attempt WHERE client_id = 'client-022')
       IS DISTINCT FROM ARRAY['GB', NULL] THEN
        RAISE EXCEPTION 'FAILED: the issuing countries were not kept as given';
    END IF;
    RAISE NOTICE 'ok: a card attempt keeps the country its card was issued in, or none when it is not known';

    BEGIN
        PERFORM pg_temp.card_attempt(3, 'gb');
        RAISE EXCEPTION 'FAILED: a lower-case country was kept';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a country is two capital letters';
    END;

    BEGIN
        PERFORM pg_temp.card_attempt(4, 'GBR');
        RAISE EXCEPTION 'FAILED: a three-letter country was kept';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a country is an ISO 3166 two-letter code';
    END;

    BEGIN
        INSERT INTO gateway.payment_attempt (
            attempt_id, order_id, client_id, method, amount_asset_key, amount, status, instrument_label, instrument_issuer_country,
            created_at, updated_at, expires_at, row_version)
        VALUES ('a0220000-0000-0000-0000-000000000005', '80000000-0000-0000-0000-000000000022', 'client-022', 'UPI', 'INR', 10000, 'STARTED',
                'success@sandbox', 'IN', '2026-11-24T12:02:00Z', '2026-11-24T12:02:00Z', '2026-11-24T12:12:00Z', 1);
        RAISE EXCEPTION 'FAILED: a UPI attempt was given an issuing country';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: only a card has an issuing country';
    END;

    BEGIN
        UPDATE gateway.payment_attempt SET instrument_issuer_country = 'IN', row_version = 2
         WHERE attempt_id = 'a0220000-0000-0000-0000-000000000001';
        RAISE EXCEPTION 'FAILED: a card''s issuing country was changed';
    EXCEPTION WHEN SQLSTATE 'PA002' THEN
        RAISE NOTICE 'ok: the issuing country never changes';
    END;

    BEGIN
        UPDATE gateway.payment_attempt SET instrument_issuer_country = 'IN', row_version = 2
         WHERE attempt_id = 'a0220000-0000-0000-0000-000000000002';
        RAISE EXCEPTION 'FAILED: a country was added to a card that had none';
    EXCEPTION WHEN SQLSTATE 'PA002' THEN
        RAISE NOTICE 'ok: nor is one added later';
    END;

    -- The rest of what an attempt is for still never changes, as before.
    BEGIN
        UPDATE gateway.payment_attempt SET instrument_last4 = '1111', row_version = 2
         WHERE attempt_id = 'a0220000-0000-0000-0000-000000000001';
        RAISE EXCEPTION 'FAILED: a card''s last digits were changed';
    EXCEPTION WHEN SQLSTATE 'PA002' THEN
        RAISE NOTICE 'ok: the last digits still never change';
    END;

    BEGIN
        UPDATE gateway.payment_attempt SET instrument_brand = 'Mastercard', row_version = 2
         WHERE attempt_id = 'a0220000-0000-0000-0000-000000000001';
        RAISE EXCEPTION 'FAILED: a card''s brand was changed';
    EXCEPTION WHEN SQLSTATE 'PA002' THEN
        RAISE NOTICE 'ok: the brand never changes';
    END;

    BEGIN
        UPDATE gateway.payment_attempt SET instrument_label = 'Visa ····9999', row_version = 2
         WHERE attempt_id = 'a0220000-0000-0000-0000-000000000001';
        RAISE EXCEPTION 'FAILED: a card''s label was changed';
    EXCEPTION WHEN SQLSTATE 'PA002' THEN
        RAISE NOTICE 'ok: the label never changes';
    END;

    BEGIN
        UPDATE gateway.payment_attempt SET status = 'DECLINED', decline_code = 'CARD_COUNTRY_NOT_ACCEPTED', row_version = 3
         WHERE attempt_id = 'a0220000-0000-0000-0000-000000000001';
        RAISE EXCEPTION 'FAILED: an attempt''s version jumped by two';
    EXCEPTION WHEN SQLSTATE 'PA002' THEN
        RAISE NOTICE 'ok: each change raises the version by exactly one';
    END;

    -- A change the guard allows still goes through: the attempt is declined, its version raised by one.
    UPDATE gateway.payment_attempt SET status = 'DECLINED', decline_code = 'CARD_COUNTRY_NOT_ACCEPTED', row_version = 2
     WHERE attempt_id = 'a0220000-0000-0000-0000-000000000001';
    INSERT INTO gateway.payment_attempt_event (attempt_id, sequence, from_status, to_status, occurred_at, reason)
    VALUES ('a0220000-0000-0000-0000-000000000001', 2, 'STARTED', 'DECLINED', '2026-11-24T12:01:00Z', 'CARD_COUNTRY_NOT_ACCEPTED');
    RAISE NOTICE 'ok: a card from another country is declined, and its country kept';
END $$;

SET CONSTRAINTS ALL IMMEDIATE;

ROLLBACK;
