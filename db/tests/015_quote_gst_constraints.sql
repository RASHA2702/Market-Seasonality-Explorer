-- Constraint tests for 015_quote_gst. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/015_quote_gst_constraints.sql

BEGIN;

INSERT INTO gateway.asset (asset_key, kind, code, network, scale, network_fee_asset_key, name) VALUES
    ('INR', 'FIAT', 'INR', NULL, 2, NULL, 'Indian Rupee'),
    ('USD', 'FIAT', 'USD', NULL, 2, NULL, 'US Dollar'),
    ('ETH@ethereum', 'CRYPTO', 'ETH', 'ethereum', 18, 'ETH@ethereum', 'Ether'),
    ('USDC@ethereum', 'CRYPTO', 'USDC', 'ethereum', 6, 'ETH@ethereum', 'USD Coin on Ethereum')
ON CONFLICT (asset_key) DO NOTHING;
INSERT INTO gateway.api_client (client_id, display_name, key_sha256) VALUES ('client-a', 'Test client', repeat('a', 64))
ON CONFLICT (client_id) DO NOTHING;

-- 10,000 paid = 150 fee + 27 GST + 9,823 converted: the figures add up with GST.
INSERT INTO gateway.quote (
    quote_id, client_id, source_asset_key, source_amount, service_fee, gst_amount, net_source_amount,
    destination_asset_key, gross_destination_amount, network_fee, destination_amount,
    market_rate, customer_rate, pivot_asset_key, pivot_amount, price_path, pricing_policy_version, created_at, expires_at)
VALUES ('70000000-0000-0000-0000-000000000015', 'client-a', 'INR', 10000, 150, 27, 9823,
        'USDC@ethereum', 115.331843, 1.5, 113.831843, 0.0118, 0.011741, 'USD', 118, '[]', 'test',
        '2026-11-28T12:00:00Z', '2026-11-28T12:01:00Z');

DO $$
DECLARE
    stored NUMERIC;
BEGIN
    -- A quote made without a GST figure (as before the migration) carries none.
    INSERT INTO gateway.quote (
        quote_id, client_id, source_asset_key, source_amount, service_fee, net_source_amount,
        destination_asset_key, gross_destination_amount, network_fee, destination_amount,
        market_rate, customer_rate, pivot_asset_key, pivot_amount, price_path, pricing_policy_version, created_at, expires_at)
    VALUES ('70000000-0000-0000-0000-000000000016', 'client-a', 'INR', 10000, 150, 9850,
            'USDC@ethereum', 115.64885, 1.5, 114.14885, 0.0118, 0.011741, 'USD', 118, '[]', 'test',
            '2026-11-28T12:00:00Z', '2026-11-28T12:01:00Z');
    SELECT gst_amount INTO stored FROM gateway.quote WHERE quote_id = '70000000-0000-0000-0000-000000000016';
    IF stored IS DISTINCT FROM 0 THEN
        RAISE EXCEPTION 'FAILED: a quote without a GST figure did not default to none (%)', stored;
    END IF;
    RAISE NOTICE 'ok: a quote without a GST figure carries none';

    BEGIN
        INSERT INTO gateway.quote (
            quote_id, client_id, source_asset_key, source_amount, service_fee, gst_amount, net_source_amount,
            destination_asset_key, gross_destination_amount, network_fee, destination_amount,
            market_rate, customer_rate, pivot_asset_key, pivot_amount, price_path, pricing_policy_version, created_at, expires_at)
        VALUES ('70000000-0000-0000-0000-000000000017', 'client-a', 'INR', 10000, 150, 27, 9850,
                'USDC@ethereum', 115.64885, 1.5, 114.14885, 0.0118, 0.011741, 'USD', 118, '[]', 'test',
                '2026-11-28T12:00:00Z', '2026-11-28T12:01:00Z');
        RAISE EXCEPTION 'FAILED: a quote whose fee and GST do not add up to what was paid was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: the amount paid must equal the fee plus the GST plus the amount converted';
    END;

    BEGIN
        INSERT INTO gateway.quote (
            quote_id, client_id, source_asset_key, source_amount, service_fee, gst_amount, net_source_amount,
            destination_asset_key, gross_destination_amount, network_fee, destination_amount,
            market_rate, customer_rate, pivot_asset_key, pivot_amount, price_path, pricing_policy_version, created_at, expires_at)
        VALUES ('70000000-0000-0000-0000-000000000018', 'client-a', 'INR', 10000, 150, -27, 9877,
                'USDC@ethereum', 115.64885, 1.5, 114.14885, 0.0118, 0.011741, 'USD', 118, '[]', 'test',
                '2026-11-28T12:00:00Z', '2026-11-28T12:01:00Z');
        RAISE EXCEPTION 'FAILED: a negative GST figure was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: GST is never negative';
    END;
END $$;

ROLLBACK;
