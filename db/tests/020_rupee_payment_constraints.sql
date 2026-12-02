-- Constraint tests for 020_rupee_payments. Runs in one transaction that is rolled back.
-- Usage: psql --set ON_ERROR_STOP=1 --file db/tests/020_rupee_payment_constraints.sql

BEGIN;
SET CONSTRAINTS ALL IMMEDIATE;

INSERT INTO gateway.asset (asset_key, kind, code, network, scale, network_fee_asset_key, name) VALUES
    ('INR', 'FIAT', 'INR', NULL, 2, NULL, 'Indian Rupee'),
    ('USD', 'FIAT', 'USD', NULL, 2, NULL, 'US Dollar'),
    ('ETH@ethereum', 'CRYPTO', 'ETH', 'ethereum', 18, 'ETH@ethereum', 'Ether'),
    ('USDC@ethereum', 'CRYPTO', 'USDC', 'ethereum', 6, 'ETH@ethereum', 'USD Coin on Ethereum')
ON CONFLICT (asset_key) DO NOTHING;
INSERT INTO gateway.api_client (client_id, display_name, key_sha256, role) VALUES
    ('merchant-020', 'Rupee merchant', repeat('2', 64), 'MERCHANT'),
    ('merchant-020b', 'Another merchant', repeat('3', 64), 'MERCHANT');
INSERT INTO gateway.merchant_payouts (client_id) VALUES ('merchant-020'), ('merchant-020b');
INSERT INTO gateway.payout_destination (
    destination_id, client_id, kind, provider, reference, display, holder_name, name_match, risk, status, registered_at, usable_from)
VALUES
    ('d0200000-0000-0000-0000-000000000001', 'merchant-020', 'BANK_ACCOUNT', 'test-partner', 'bnf_020a', 'Test Bank XXXX0001',
     'Rupee merchant', 'MATCHED', 'LOW', 'APPROVED', '2026-11-25T00:00:00Z', '2026-11-26T00:00:00Z'),
    ('d0200000-0000-0000-0000-000000000002', 'merchant-020', 'UPI_ADDRESS', 'test-partner', 'bnf_020b', 't***@testbank',
     'Rupee merchant', 'MATCHED', 'LOW', 'APPROVED', '2026-11-25T00:00:00Z', '2026-11-26T00:00:00Z'),
    ('d0200000-0000-0000-0000-000000000003', 'merchant-020b', 'BANK_ACCOUNT', 'test-partner', 'bnf_020c', 'Test Bank XXXX0003',
     'Another merchant', 'MATCHED', 'LOW', 'APPROVED', '2026-11-25T00:00:00Z', '2026-11-26T00:00:00Z');

-- A payment of 10,000 rupees paid in 118 USDC, the merchant paid in rupees by IMPS:
-- 10,000 = 50 spread + 150 fee + 27 GST + 5 payout charge + 9,768 to the merchant.
CREATE FUNCTION pg_temp.rupee_payment(
    payment_id UUID,
    status TEXT DEFAULT 'AWAITING_DEPOSIT',
    client_id TEXT DEFAULT 'merchant-020',
    destination UUID DEFAULT 'd0200000-0000-0000-0000-000000000001',
    settlement_kind TEXT DEFAULT 'RUPEES',
    price_asset TEXT DEFAULT 'INR',
    price NUMERIC DEFAULT 10000,
    spread NUMERIC DEFAULT 50,
    payout_fee NUMERIC DEFAULT 5,
    settlement NUMERIC DEFAULT 9768,
    rail TEXT DEFAULT 'IMPS',
    merchant_address TEXT DEFAULT '',
    network_fee NUMERIC DEFAULT 0,
    settlement_transfer JSONB DEFAULT NULL,
    settlement_hash TEXT DEFAULT NULL,
    sale_provider TEXT DEFAULT NULL,
    sale_execution_id TEXT DEFAULT NULL,
    sale_proceeds NUMERIC DEFAULT NULL,
    sale_rate NUMERIC DEFAULT NULL,
    sold_at TIMESTAMPTZ DEFAULT NULL) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.crypto_payment (
        payment_id, client_id, customer_id, merchant_address, status,
        price_asset_key, price_amount, pay_asset_key, pay_amount, market_rate,
        settlement_kind, service_fee, gst_amount, network_fee, settlement_amount, spread, payout_fee, payout_rail, payout_destination_id,
        pivot_amount, pivot_asset_key, price_path, pricing_policy_version, quote_created_at, pay_by,
        settlement_transfer, settlement_transaction_hash,
        sale_provider, sale_execution_id, sale_proceeds, sale_rate, sold_at, created_at, updated_at)
    VALUES (
        payment_id, client_id, 'cust_verified', merchant_address, status,
        price_asset, price, 'USDC@ethereum', 118, 0.0118,
        settlement_kind, 150, 27, network_fee, settlement, spread, payout_fee, rail, destination,
        118, 'USD', '[]', 'test', '2026-12-02T10:00:00Z', '2026-12-02T10:30:00Z',
        settlement_transfer, settlement_hash,
        sale_provider, sale_execution_id, sale_proceeds, sale_rate, sold_at, '2026-12-02T10:00:00Z', '2026-12-02T10:00:00Z')
$$;

-- A sold one, to send payouts for.
CREATE FUNCTION pg_temp.sold_payment(payment_id UUID, sale_execution_id TEXT, status TEXT DEFAULT 'SOLD') RETURNS VOID LANGUAGE sql AS $$
    SELECT pg_temp.rupee_payment(payment_id, status => status, sale_provider => 'test-exchange', sale_execution_id => sale_execution_id,
                                 sale_proceeds => 9990, sale_rate => 84.66, sold_at => '2026-12-02T10:05:00Z')
$$;

CREATE FUNCTION pg_temp.payout(
    payment_id UUID,
    attempt INTEGER,
    reference TEXT,
    amount NUMERIC DEFAULT 9768,
    rail TEXT DEFAULT 'IMPS',
    label TEXT DEFAULT 'Test Bank XXXX0001',
    initiated_at TIMESTAMPTZ DEFAULT '2026-12-02T10:06:00Z',
    completed_at TIMESTAMPTZ DEFAULT NULL) RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.crypto_payment_payout (
        payment_id, attempt, provider, reference, rail, amount, network_fee_paid, destination_label, initiated_at, completed_at)
    VALUES (payment_id, attempt, 'test-network', reference, rail, amount, 5, label, initiated_at, completed_at)
$$;

-- A payment paid in the stablecoin, with its own figures (118 = 1.77 + 0.3186 + 1.5 + 114.4114), and whatever rupee field a test adds.
CREATE FUNCTION pg_temp.stablecoin_payment(
    payment_id UUID,
    spread NUMERIC DEFAULT NULL,
    payout_fee NUMERIC DEFAULT NULL,
    rail TEXT DEFAULT NULL,
    destination UUID DEFAULT NULL,
    merchant_address TEXT DEFAULT '0x1111111111111111111111111111111111111111',
    status TEXT DEFAULT 'AWAITING_DEPOSIT') RETURNS VOID LANGUAGE sql AS $$
    INSERT INTO gateway.crypto_payment (
        payment_id, client_id, customer_id, merchant_address, status, price_asset_key, price_amount, pay_asset_key, pay_amount,
        market_rate, settlement_kind, service_fee, gst_amount, network_fee, settlement_amount, spread, payout_fee, payout_rail,
        payout_destination_id, pivot_amount, pivot_asset_key, price_path, pricing_policy_version, quote_created_at, pay_by,
        created_at, updated_at)
    VALUES (
        payment_id, 'merchant-020', 'cust_verified', merchant_address, status, 'INR', 10000,
        'USDC@ethereum', 118, 0.0118, 'STABLECOIN', 1.77, 0.3186, 1.5, 114.4114, spread, payout_fee, rail, destination, 118, 'USD',
        '[]', 'test', '2026-12-02T10:00:00Z', '2026-12-02T10:30:00Z', '2026-12-02T10:00:00Z', '2026-12-02T10:00:00Z')
$$;

SELECT pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000001');

DO $$
BEGIN
    RAISE NOTICE 'ok: a payment paid in rupees is stored with its own figures';

    -- ---- the figures of a payment paid in rupees ----
    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000002', settlement => 9768.01);
        RAISE EXCEPTION 'FAILED: rupee figures that do not add up to the price were accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: the spread, fee, GST, payout charge and the merchant''s share add up to the price';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000003', spread => -50, settlement => 9868);
        RAISE EXCEPTION 'FAILED: a negative spread was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: the spread is never negative';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000004', payout_fee => -5, settlement => 9778);
        RAISE EXCEPTION 'FAILED: a negative payout charge was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: the payout charge is never negative';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000040', spread => NULL);
        RAISE EXCEPTION 'FAILED: a payment paid in rupees had no spread';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payment paid in rupees states its spread, even a spread of nothing';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000041', payout_fee => NULL);
        RAISE EXCEPTION 'FAILED: a payment paid in rupees had no payout charge';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payment paid in rupees states the payout network''s charge';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000005', merchant_address => '0x1111111111111111111111111111111111111111');
        RAISE EXCEPTION 'FAILED: a payment paid in rupees had a wallet';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payment paid in rupees has no wallet';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000006', network_fee => 1.5);
        RAISE EXCEPTION 'FAILED: a payment paid in rupees recovered a network fee';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payment paid in rupees recovers no network fee: nothing goes on the chain to the merchant';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000007', price_asset => 'USD');
        RAISE EXCEPTION 'FAILED: a payment paid in rupees was priced in dollars';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payment paid in rupees is priced in rupees';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000008', destination => NULL);
        RAISE EXCEPTION 'FAILED: a payment paid in rupees had nowhere to be paid';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payment paid in rupees names where the merchant is paid';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000009', rail => NULL);
        RAISE EXCEPTION 'FAILED: a payment paid in rupees had no payout network';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payment paid in rupees names its payout network';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000010', rail => 'CHEQUE');
        RAISE EXCEPTION 'FAILED: an unknown payout network was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: the payout network is UPI, IMPS, NEFT or RTGS';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000011', destination => 'd0200000-0000-0000-0000-000000000003');
        RAISE EXCEPTION 'FAILED: a payment named another merchant''s bank account';
    EXCEPTION WHEN foreign_key_violation THEN
        RAISE NOTICE 'ok: a payment can only be paid into its own merchant''s destination';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000012', destination => 'd0200000-0000-0000-0000-0000000000ff');
        RAISE EXCEPTION 'FAILED: a payment named a destination that does not exist';
    EXCEPTION WHEN foreign_key_violation THEN
        RAISE NOTICE 'ok: a payment names a destination that exists';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000013',
            settlement_transfer => '{"x":1}'::jsonb, settlement_hash => '0xrupee');
        RAISE EXCEPTION 'FAILED: a payment paid in rupees was settled on the chain';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payment paid in rupees is never sent to the merchant on the chain';
    END;

    -- ---- a payment paid in the stablecoin keeps its own rules ----
    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000014', settlement_kind => 'STABLECOIN',
            merchant_address => '0x1111111111111111111111111111111111111111');
        RAISE EXCEPTION 'FAILED: a payment paid in the stablecoin carried rupee figures';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payment paid in the stablecoin has no spread, payout charge, network or destination';
    END;

    PERFORM pg_temp.stablecoin_payment('a2000000-0000-0000-0000-000000000042');
    RAISE NOTICE 'ok: a payment paid in the stablecoin is stored as before';

    BEGIN
        PERFORM pg_temp.stablecoin_payment('a2000000-0000-0000-0000-000000000043', spread => 0);
        RAISE EXCEPTION 'FAILED: a payment paid in the stablecoin had a spread';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payment paid in the stablecoin has no spread';
    END;

    BEGIN
        PERFORM pg_temp.stablecoin_payment('a2000000-0000-0000-0000-000000000044', payout_fee => 0);
        RAISE EXCEPTION 'FAILED: a payment paid in the stablecoin had a payout charge';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payment paid in the stablecoin has no payout charge';
    END;

    BEGIN
        PERFORM pg_temp.stablecoin_payment('a2000000-0000-0000-0000-000000000045', rail => 'UPI');
        RAISE EXCEPTION 'FAILED: a payment paid in the stablecoin had a payout network';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payment paid in the stablecoin has no payout network';
    END;

    BEGIN
        PERFORM pg_temp.stablecoin_payment('a2000000-0000-0000-0000-000000000046', destination => 'd0200000-0000-0000-0000-000000000001');
        RAISE EXCEPTION 'FAILED: a payment paid in the stablecoin named a bank account';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payment paid in the stablecoin has no payout destination';
    END;

    BEGIN
        PERFORM pg_temp.stablecoin_payment('a2000000-0000-0000-0000-000000000047', merchant_address => ' ');
        RAISE EXCEPTION 'FAILED: a payment paid in the stablecoin had no wallet';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payment paid in the stablecoin names the wallet it is paid into';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000015', settlement_kind => 'EUROS');
        RAISE EXCEPTION 'FAILED: an unknown way of paying the merchant was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a merchant is paid in the stablecoin or in rupees';
    END;

    -- ---- the sale ----
    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000016', sale_execution_id => 'sale_016');
        RAISE EXCEPTION 'FAILED: a sale without its exchange, proceeds, rate and time was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a sale is recorded whole';
    END;

    -- Each part of a sale is needed on its own.
    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000048', sale_execution_id => 'sale_048',
            sale_proceeds => 9990, sale_rate => 84.66, sold_at => '2026-12-02T10:05:00Z');
        RAISE EXCEPTION 'FAILED: a sale without its exchange was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a sale names its exchange';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000049', sale_provider => 'test-exchange',
            sale_proceeds => 9990, sale_rate => 84.66, sold_at => '2026-12-02T10:05:00Z');
        RAISE EXCEPTION 'FAILED: a sale without the exchange''s reference was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a sale carries the exchange''s reference';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000050', sale_provider => 'test-exchange', sale_execution_id => 'sale_050',
            sale_rate => 84.66, sold_at => '2026-12-02T10:05:00Z');
        RAISE EXCEPTION 'FAILED: a sale without proceeds was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a sale says what it brought in';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000051', sale_provider => 'test-exchange', sale_execution_id => 'sale_051',
            sale_proceeds => 9990, sold_at => '2026-12-02T10:05:00Z');
        RAISE EXCEPTION 'FAILED: a sale without its rate was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a sale says at what rate';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000052', sale_provider => 'test-exchange', sale_execution_id => 'sale_052',
            sale_proceeds => 9990, sale_rate => 84.66);
        RAISE EXCEPTION 'FAILED: a sale without its time was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a sale says when';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000053', sale_provider => ' ', sale_execution_id => 'sale_053',
            sale_proceeds => 9990, sale_rate => 84.66, sold_at => '2026-12-02T10:05:00Z');
        RAISE EXCEPTION 'FAILED: a sale on a blank exchange was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a sale''s exchange is never blank';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000054', sale_provider => repeat('x', 65), sale_execution_id => 'sale_054',
            sale_proceeds => 9990, sale_rate => 84.66, sold_at => '2026-12-02T10:05:00Z');
        RAISE EXCEPTION 'FAILED: an exchange name of 65 characters was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: an exchange''s name is at most 64 characters';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000055', sale_provider => 'test-exchange', sale_execution_id => ' ',
            sale_proceeds => 9990, sale_rate => 84.66, sold_at => '2026-12-02T10:05:00Z');
        RAISE EXCEPTION 'FAILED: a sale with a blank reference was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a sale''s reference is never blank';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000056', sale_provider => 'test-exchange', sale_execution_id => repeat('x', 129),
            sale_proceeds => 9990, sale_rate => 84.66, sold_at => '2026-12-02T10:05:00Z');
        RAISE EXCEPTION 'FAILED: a sale reference of 129 characters was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a sale''s reference is at most 128 characters';
    END;

    BEGIN
        PERFORM pg_temp.sold_payment('a2000000-0000-0000-0000-000000000017', 'sale_017', status => 'AWAITING_DEPOSIT');
        UPDATE gateway.crypto_payment SET sale_proceeds = 0 WHERE payment_id = 'a2000000-0000-0000-0000-000000000017';
        RAISE EXCEPTION 'FAILED: a sale for nothing was accepted';
    EXCEPTION WHEN check_violation OR SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: a sale brings in a positive amount, and cannot be changed';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000018', sale_provider => 'test-exchange',
            sale_execution_id => 'sale_018', sale_proceeds => 0, sale_rate => 84.66, sold_at => '2026-12-02T10:05:00Z');
        RAISE EXCEPTION 'FAILED: a sale for nothing was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a sale brings in a positive amount';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000019', sale_provider => 'test-exchange',
            sale_execution_id => 'sale_019', sale_proceeds => 9990, sale_rate => 0, sold_at => '2026-12-02T10:05:00Z');
        RAISE EXCEPTION 'FAILED: a sale at no rate was accepted';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a sale has a positive rate';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000020', status => 'SOLD');
        RAISE EXCEPTION 'FAILED: a payment was sold without a sale';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payment is sold only with its sale';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000057', status => 'PAYOUT_INITIATED');
        RAISE EXCEPTION 'FAILED: a payout was sent for a payment never sold';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: no payout is on its way before the sale';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000021', status => 'PAYOUT_FAILED');
        RAISE EXCEPTION 'FAILED: a payout failed for a payment never sold';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: nothing is paid out before the sale';
    END;

    BEGIN
        PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000022', status => 'COMPLETED');
        RAISE EXCEPTION 'FAILED: a payment paid in rupees completed without a sale';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payment paid in rupees is complete only after its sale';
    END;

    PERFORM pg_temp.sold_payment('a2000000-0000-0000-0000-000000000023', 'sale_023');
    BEGIN
        PERFORM pg_temp.sold_payment('a2000000-0000-0000-0000-000000000024', 'sale_023');
        RAISE EXCEPTION 'FAILED: one trade sold two payments';
    EXCEPTION WHEN unique_violation THEN
        RAISE NOTICE 'ok: an exchange''s trade sells one payment only';
    END;

    BEGIN
        INSERT INTO gateway.crypto_payment (
            payment_id, client_id, customer_id, merchant_address, status, price_asset_key, price_amount, pay_asset_key, pay_amount,
            market_rate, settlement_kind, service_fee, gst_amount, network_fee, settlement_amount, pivot_amount, pivot_asset_key,
            price_path, pricing_policy_version, quote_created_at, pay_by, sale_provider, sale_execution_id, sale_proceeds, sale_rate,
            sold_at, created_at, updated_at)
        VALUES (
            'a2000000-0000-0000-0000-000000000025', 'merchant-020', 'cust_verified', '0x1111111111111111111111111111111111111111',
            'AWAITING_DEPOSIT', 'INR', 10000, 'USDC@ethereum', 118, 0.0118, 'STABLECOIN', 1.77, 0.3186, 1.5, 114.4114, 118, 'USD',
            '[]', 'test', '2026-12-02T10:00:00Z', '2026-12-02T10:30:00Z', 'test-exchange', 'sale_025', 9990, 84.66,
            '2026-12-02T10:05:00Z', '2026-12-02T10:00:00Z', '2026-12-02T10:00:00Z');
        RAISE EXCEPTION 'FAILED: a payment paid in the stablecoin was sold';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: only a payment paid in rupees is sold';
    END;

    -- ---- what the quote says never changes; only the progress does ----
    UPDATE gateway.crypto_payment SET status = 'EXPIRED', updated_at = '2026-12-02T10:31:00Z'
     WHERE payment_id = 'a2000000-0000-0000-0000-000000000001';
    RAISE NOTICE 'ok: a payment''s progress can be saved';

    BEGIN
        UPDATE gateway.crypto_payment SET settlement_amount = 9769, spread = 49 WHERE payment_id = 'a2000000-0000-0000-0000-000000000001';
        RAISE EXCEPTION 'FAILED: the merchant''s share was changed after the quote';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: the merchant''s share is fixed in the quote';
    END;

    -- Every part of the quote, changed on its own, is refused by the guard itself (not by some other rule it happens to break).
    DECLARE
        change TEXT;
    BEGIN
        FOREACH change IN ARRAY ARRAY[
            'client_id = ''merchant-020b''', 'customer_id = ''cust_other''', 'merchant_address = ''0x1''', 'price_asset_key = ''USD''',
            'price_amount = price_amount + 1', 'pay_asset_key = ''ETH@ethereum''', 'pay_amount = pay_amount + 1',
            'market_rate = market_rate * 2', 'settlement_kind = ''STABLECOIN''', 'service_fee = service_fee + 1',
            'gst_amount = gst_amount + 1', 'network_fee = network_fee + 1', 'settlement_amount = settlement_amount + 1',
            'spread = spread + 1', 'payout_fee = payout_fee + 1', 'payout_rail = ''NEFT''',
            'payout_destination_id = ''d0200000-0000-0000-0000-000000000002''', 'pivot_amount = pivot_amount + 1',
            'pivot_asset_key = ''INR''', 'price_path = ''[{"x":1}]''', 'pricing_policy_version = ''other''',
            'quote_created_at = quote_created_at - interval ''1 minute''', 'pay_by = pay_by + interval ''1 hour''',
            'created_at = created_at - interval ''1 minute''']
        LOOP
            BEGIN
                EXECUTE 'UPDATE gateway.crypto_payment SET ' || change || ' WHERE payment_id = ''a2000000-0000-0000-0000-000000000001''';
                RAISE EXCEPTION 'FAILED: % was accepted after the quote', change;
            EXCEPTION WHEN SQLSTATE 'LG004' THEN
                NULL;
            END;
        END LOOP;
        RAISE NOTICE 'ok: no part of the quote can change once stored, each of its 24 parts tried alone';
    END;

    BEGIN
        UPDATE gateway.crypto_payment SET payout_destination_id = 'd0200000-0000-0000-0000-000000000002', payout_rail = 'UPI', payout_fee = 0,
               settlement_amount = 9773
         WHERE payment_id = 'a2000000-0000-0000-0000-000000000001';
        RAISE EXCEPTION 'FAILED: where the merchant is paid was changed after the quote';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: where the merchant is paid is fixed in the quote';
    END;

    BEGIN
        UPDATE gateway.crypto_payment SET price_path = '[{"x":1}]' WHERE payment_id = 'a2000000-0000-0000-0000-000000000001';
        RAISE EXCEPTION 'FAILED: the prices a quote was made from were changed';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: the prices behind a quote are kept as they were';
    END;

    BEGIN
        UPDATE gateway.crypto_payment SET pay_by = '2026-12-02T11:30:00Z' WHERE payment_id = 'a2000000-0000-0000-0000-000000000001';
        RAISE EXCEPTION 'FAILED: the time to pay was extended after the quote';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: the time to pay is fixed in the quote';
    END;

    -- A sale is recorded once and never changes.
    PERFORM pg_temp.rupee_payment('a2000000-0000-0000-0000-000000000026', status => 'READY_TO_SETTLE');
    UPDATE gateway.crypto_payment
       SET status = 'SOLD', sale_provider = 'test-exchange', sale_execution_id = 'sale_026', sale_proceeds = 9990, sale_rate = 84.66,
           sold_at = '2026-12-02T10:05:00Z'
     WHERE payment_id = 'a2000000-0000-0000-0000-000000000026';
    RAISE NOTICE 'ok: a sale can be recorded on a payment ready to settle';

    BEGIN
        UPDATE gateway.crypto_payment SET sale_proceeds = 10990 WHERE payment_id = 'a2000000-0000-0000-0000-000000000026';
        RAISE EXCEPTION 'FAILED: a recorded sale was changed';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: a recorded sale cannot be changed';
    END;

    DECLARE
        change TEXT;
    BEGIN
        FOREACH change IN ARRAY ARRAY[
            'sale_provider = ''other-exchange''', 'sale_execution_id = ''sale_other''', 'sale_proceeds = sale_proceeds + 1',
            'sale_rate = sale_rate * 2', 'sold_at = sold_at + interval ''1 minute''']
        LOOP
            BEGIN
                EXECUTE 'UPDATE gateway.crypto_payment SET ' || change || ' WHERE payment_id = ''a2000000-0000-0000-0000-000000000026''';
                RAISE EXCEPTION 'FAILED: % was accepted on a recorded sale', change;
            EXCEPTION WHEN SQLSTATE 'LG004' THEN
                NULL;
            END;
        END LOOP;
        RAISE NOTICE 'ok: no part of a recorded sale can change, each of its 5 parts tried alone';
    END;

    BEGIN
        UPDATE gateway.crypto_payment SET status = 'READY_TO_SETTLE', sale_provider = NULL, sale_execution_id = NULL, sale_proceeds = NULL,
               sale_rate = NULL, sold_at = NULL
         WHERE payment_id = 'a2000000-0000-0000-0000-000000000026';
        RAISE EXCEPTION 'FAILED: a recorded sale was removed';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: a recorded sale cannot be removed';
    END;

    -- ---- the payouts ----
    PERFORM pg_temp.payout('a2000000-0000-0000-0000-000000000026', 1, 'UTR000000000001');
    RAISE NOTICE 'ok: a payout of a sold payment is recorded';

    BEGIN
        PERFORM pg_temp.payout('a2000000-0000-0000-0000-000000000026', 1, 'UTR000000000002');
        RAISE EXCEPTION 'FAILED: two payouts had the same number';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: each payout of a payment has its own number';
    END;

    -- The key holds it too, on its own: the check above is switched off inside the attempt, which is undone either way.
    BEGIN
        ALTER TABLE gateway.crypto_payment_payout DISABLE TRIGGER crypto_payment_payout_fits;
        PERFORM pg_temp.payout('a2000000-0000-0000-0000-000000000026', 1, 'UTR000000000002');
        RAISE EXCEPTION 'FAILED: two payouts had the same number once the check was off';
    EXCEPTION WHEN unique_violation THEN
        RAISE NOTICE 'ok: a payment''s payouts are keyed by their number';
    END;

    BEGIN
        PERFORM pg_temp.payout('a2000000-0000-0000-0000-000000000026', 3, 'UTR000000000003');
        RAISE EXCEPTION 'FAILED: a payout skipped a number';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: payouts are numbered in order';
    END;

    BEGIN
        PERFORM pg_temp.payout('a2000000-0000-0000-0000-000000000026', 2, 'UTR000000000004', amount => 9769);
        RAISE EXCEPTION 'FAILED: a payout of another amount was recorded';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: a payout is exactly the merchant''s share';
    END;

    BEGIN
        PERFORM pg_temp.payout('a2000000-0000-0000-0000-000000000026', 2, 'UTR000000000005', rail => 'RTGS');
        RAISE EXCEPTION 'FAILED: a payout over another network was recorded';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: a payout goes over the network the quote chose';
    END;

    BEGIN
        PERFORM pg_temp.payout('a2000000-0000-0000-0000-000000000001', 1, 'UTR000000000006');
        RAISE EXCEPTION 'FAILED: a payout was recorded for a payment never sold';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: only a sold payment is paid out';
    END;

    BEGIN
        PERFORM pg_temp.payout('a2000000-0000-0000-0000-000000000026', 2, 'UTR000000000001');
        RAISE EXCEPTION 'FAILED: one network reference named two payouts';
    EXCEPTION WHEN unique_violation THEN
        RAISE NOTICE 'ok: a network''s reference names one payout';
    END;

    BEGIN
        PERFORM pg_temp.payout('a2000000-0000-0000-0000-000000000026', 2, 'UTR000000000027', label => 'Test Bank X00001');
        RAISE EXCEPTION 'FAILED: a payout''s label carried five digits in a row';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: five digits in a row are already too many for a payout''s label';
    END;

    BEGIN
        PERFORM pg_temp.payout('a2000000-0000-0000-0000-000000000026', 2, 'UTR000000000007', label => 'Account 100000000001');
        RAISE EXCEPTION 'FAILED: a payout''s label carried a whole account number';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payout''s label never carries more than four digits in a row';
    END;

    BEGIN
        INSERT INTO gateway.crypto_payment_payout (payment_id, attempt, provider, reference, rail, amount, network_fee_paid, destination_label, initiated_at)
        VALUES ('a2000000-0000-0000-0000-000000000026', 2, ' ', 'UTR000000000020', 'IMPS', 9768, 5, 'Test Bank XXXX0001', '2026-12-02T10:21:00Z');
        RAISE EXCEPTION 'FAILED: a payout over a blank network was recorded';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payout names its network''s provider';
    END;

    BEGIN
        INSERT INTO gateway.crypto_payment_payout (payment_id, attempt, provider, reference, rail, amount, network_fee_paid, destination_label, initiated_at)
        VALUES ('a2000000-0000-0000-0000-000000000026', 2, repeat('x', 65), 'UTR000000000021', 'IMPS', 9768, 5, 'Test Bank XXXX0001', '2026-12-02T10:21:00Z');
        RAISE EXCEPTION 'FAILED: a provider name of 65 characters was recorded';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payout''s provider name is at most 64 characters';
    END;

    BEGIN
        INSERT INTO gateway.crypto_payment_payout (payment_id, attempt, provider, reference, rail, amount, network_fee_paid, destination_label, initiated_at)
        VALUES ('a2000000-0000-0000-0000-000000000026', 2, 'test-network', ' ', 'IMPS', 9768, 5, 'Test Bank XXXX0001', '2026-12-02T10:21:00Z');
        RAISE EXCEPTION 'FAILED: a payout without the network''s reference was recorded';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payout carries the network''s reference';
    END;

    BEGIN
        INSERT INTO gateway.crypto_payment_payout (payment_id, attempt, provider, reference, rail, amount, network_fee_paid, destination_label, initiated_at)
        VALUES ('a2000000-0000-0000-0000-000000000026', 2, 'test-network', repeat('x', 129), 'IMPS', 9768, 5, 'Test Bank XXXX0001', '2026-12-02T10:21:00Z');
        RAISE EXCEPTION 'FAILED: a network reference of 129 characters was recorded';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a network''s reference is at most 128 characters';
    END;

    BEGIN
        INSERT INTO gateway.crypto_payment_payout (payment_id, attempt, provider, reference, rail, amount, network_fee_paid, destination_label, initiated_at)
        VALUES ('a2000000-0000-0000-0000-000000000026', 2, 'test-network', 'UTR000000000022', 'IMPS', 9768, -0.01, 'Test Bank XXXX0001', '2026-12-02T10:21:00Z');
        RAISE EXCEPTION 'FAILED: a network was recorded paying us for a payout';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: what the network charged is never negative';
    END;

    BEGIN
        PERFORM pg_temp.payout('a2000000-0000-0000-0000-000000000026', 2, 'UTR000000000023', label => ' ');
        RAISE EXCEPTION 'FAILED: a payout with a blank label was recorded';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payout says where it went';
    END;

    BEGIN
        PERFORM pg_temp.payout('a2000000-0000-0000-0000-000000000026', 2, 'UTR000000000024', label => repeat('x', 101));
        RAISE EXCEPTION 'FAILED: a label of 101 characters was recorded';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payout''s label is at most 100 characters';
    END;

    -- The payout's own checks hold too when the check against the payment is switched off (inside the attempt only).
    BEGIN
        ALTER TABLE gateway.crypto_payment_payout DISABLE TRIGGER crypto_payment_payout_fits;
        PERFORM pg_temp.payout('a2000000-0000-0000-0000-000000000026', 2, 'UTR000000000025', rail => 'CHEQUE');
        RAISE EXCEPTION 'FAILED: a payout over an unknown network was recorded';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payout goes over UPI, IMPS, NEFT or RTGS';
    END;

    BEGIN
        ALTER TABLE gateway.crypto_payment_payout DISABLE TRIGGER crypto_payment_payout_fits;
        PERFORM pg_temp.payout('a2000000-0000-0000-0000-000000000026', 2, 'UTR000000000026', amount => 0);
        RAISE EXCEPTION 'FAILED: a payout of nothing was recorded';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payout is of a positive amount';
    END;

    BEGIN
        PERFORM pg_temp.payout('a2000000-0000-0000-0000-000000000026', 2, 'UTR000000000008',
            initiated_at => '2026-12-02T10:20:00Z', completed_at => '2026-12-02T10:19:59Z');
        RAISE EXCEPTION 'FAILED: a payout was confirmed before it was sent';
    EXCEPTION WHEN check_violation THEN
        RAISE NOTICE 'ok: a payout is confirmed after it was sent';
    END;

    -- The first attempt failed; a second is sent. The first can no longer be confirmed: it was followed by another.
    PERFORM pg_temp.payout('a2000000-0000-0000-0000-000000000026', 2, 'UTR000000000009', initiated_at => '2026-12-02T10:21:00Z');
    BEGIN
        UPDATE gateway.crypto_payment_payout SET completed_at = '2026-12-02T10:22:00Z'
         WHERE payment_id = 'a2000000-0000-0000-0000-000000000026' AND attempt = 1;
        RAISE EXCEPTION 'FAILED: a payout followed by another was confirmed';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: only the latest payout can be confirmed';
    END;

    UPDATE gateway.crypto_payment_payout SET completed_at = '2026-12-02T10:22:00Z'
     WHERE payment_id = 'a2000000-0000-0000-0000-000000000026' AND attempt = 2;
    RAISE NOTICE 'ok: the latest payout is confirmed';

    BEGIN
        UPDATE gateway.crypto_payment_payout SET completed_at = '2026-12-02T10:23:00Z'
         WHERE payment_id = 'a2000000-0000-0000-0000-000000000026' AND attempt = 2;
        RAISE EXCEPTION 'FAILED: a confirmation was changed';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: a confirmation is added once and never changed';
    END;

    BEGIN
        UPDATE gateway.crypto_payment_payout SET reference = 'UTR000000000010'
         WHERE payment_id = 'a2000000-0000-0000-0000-000000000026' AND attempt = 1;
        RAISE EXCEPTION 'FAILED: a payout''s reference was changed';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: what was sent is never edited';
    END;

    BEGIN
        PERFORM pg_temp.payout('a2000000-0000-0000-0000-000000000026', 3, 'UTR000000000011', initiated_at => '2026-12-02T10:30:00Z');
        RAISE EXCEPTION 'FAILED: a payment was paid out twice';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: once a payout is confirmed, nothing more is sent';
    END;

    BEGIN
        DELETE FROM gateway.crypto_payment_payout WHERE payment_id = 'a2000000-0000-0000-0000-000000000026';
        RAISE EXCEPTION 'FAILED: payouts were deleted';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        RAISE NOTICE 'ok: payouts are never deleted';
    END;

    BEGIN
        TRUNCATE gateway.crypto_payment_payout;
        RAISE EXCEPTION 'FAILED: payouts were truncated';
    EXCEPTION WHEN SQLSTATE 'LG003' THEN
        RAISE NOTICE 'ok: payouts are never truncated';
    END;

    -- At most one confirmed payout per payment, even if the order of the checks were ever changed.
    BEGIN
        ALTER TABLE gateway.crypto_payment_payout DISABLE TRIGGER crypto_payment_payout_fits;
        PERFORM pg_temp.payout('a2000000-0000-0000-0000-000000000026', 3, 'UTR000000000012',
            initiated_at => '2026-12-02T10:30:00Z', completed_at => '2026-12-02T10:31:00Z');
        RAISE EXCEPTION 'FAILED: a second confirmed payout was recorded';
    EXCEPTION WHEN unique_violation THEN
        RAISE NOTICE 'ok: a payment has at most one confirmed payout';
    END;

    -- What was sent is never edited, each part tried alone on a payout still waiting for its confirmation (and the confirmation
    -- given at the same time, so that only the edit is refused).
    PERFORM pg_temp.sold_payment('a2000000-0000-0000-0000-000000000028', 'sale_028', status => 'PAYOUT_INITIATED');
    PERFORM pg_temp.payout('a2000000-0000-0000-0000-000000000028', 1, 'UTR000000000030');
    DECLARE
        change TEXT;
    BEGIN
        FOREACH change IN ARRAY ARRAY[
            'payment_id = ''a2000000-0000-0000-0000-000000000026''', 'attempt = 2', 'provider = ''other-network''',
            'reference = ''UTR000000000031''', 'rail = ''NEFT''', 'amount = amount + 1', 'network_fee_paid = network_fee_paid + 1',
            'destination_label = ''Test Bank XXXX0002''', 'initiated_at = initiated_at - interval ''1 minute''']
        LOOP
            BEGIN
                EXECUTE 'UPDATE gateway.crypto_payment_payout SET ' || change || ', completed_at = ''2026-12-02T11:00:00Z''' ||
                        ' WHERE payment_id = ''a2000000-0000-0000-0000-000000000028'' AND attempt = 1';
                RAISE EXCEPTION 'FAILED: % was accepted on a payout', change;
            EXCEPTION WHEN SQLSTATE 'LG004' THEN
                NULL;
            END;
        END LOOP;
        RAISE NOTICE 'ok: nothing sent can be edited, each of the 9 parts of a payout tried alone';
    END;

    BEGIN
        UPDATE gateway.crypto_payment_payout SET completed_at = NULL
         WHERE payment_id = 'a2000000-0000-0000-0000-000000000028' AND attempt = 1;
        RAISE EXCEPTION 'FAILED: a payout was saved without its confirmation';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: a payout is changed only to add its confirmation';
    END;

    UPDATE gateway.crypto_payment_payout SET completed_at = '2026-12-02T11:00:00Z'
     WHERE payment_id = 'a2000000-0000-0000-0000-000000000028' AND attempt = 1;
    RAISE NOTICE 'ok: a payout still waiting is confirmed';

    -- A payment paid in the stablecoin is never paid out in rupees.
    INSERT INTO gateway.crypto_payment (
        payment_id, client_id, customer_id, merchant_address, status, price_asset_key, price_amount, pay_asset_key, pay_amount,
        market_rate, settlement_kind, service_fee, gst_amount, network_fee, settlement_amount, pivot_amount, pivot_asset_key,
        price_path, pricing_policy_version, quote_created_at, pay_by, created_at, updated_at)
    VALUES (
        'a2000000-0000-0000-0000-000000000027', 'merchant-020', 'cust_verified', '0x1111111111111111111111111111111111111111',
        'READY_TO_SETTLE', 'INR', 10000, 'USDC@ethereum', 118, 0.0118, 'STABLECOIN', 1.77, 0.3186, 1.5, 114.4114, 118, 'USD',
        '[]', 'test', '2026-12-02T10:00:00Z', '2026-12-02T10:30:00Z', '2026-12-02T10:00:00Z', '2026-12-02T10:00:00Z');
    BEGIN
        PERFORM pg_temp.payout('a2000000-0000-0000-0000-000000000027', 1, 'UTR000000000013', amount => 114.4114);
        RAISE EXCEPTION 'FAILED: a payment paid in the stablecoin was paid out in rupees';
    EXCEPTION WHEN SQLSTATE 'LG004' THEN
        RAISE NOTICE 'ok: a payment paid in the stablecoin is never paid out in rupees';
    END;

    -- The sweep's index covers the steps of paying in rupees.
    IF (SELECT indexdef FROM pg_indexes WHERE schemaname = 'gateway' AND indexname = 'ix_crypto_payment_actionable')
       !~ 'SOLD.*PAYOUT_INITIATED.*PAYOUT_FAILED' THEN
        RAISE EXCEPTION 'FAILED: the sweep''s index leaves out the steps of paying in rupees';
    END IF;
    RAISE NOTICE 'ok: the sweep''s index covers sold payments and payouts on their way or failed';
END $$;

ROLLBACK;
