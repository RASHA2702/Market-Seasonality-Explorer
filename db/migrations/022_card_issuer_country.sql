-- Risk rules (milestone M2), second part: the country of the bank that issued a card, as the card network reports it, is kept with
-- each attempt, so a person can see why a card was declined by the country rule and where a paid card came from. It is a two-letter
-- ISO 3166 code, only ever on a card (UPI is domestic), and like everything else an attempt is for, it never changes.
-- One transaction; records itself in ops.schema_migration.

BEGIN;

ALTER TABLE gateway.payment_attempt
    ADD COLUMN instrument_issuer_country TEXT CHECK (instrument_issuer_country ~ '^[A-Z]{2}$'),
    ADD CONSTRAINT ck_payment_attempt_issuer_country_on_cards CHECK (instrument_issuer_country IS NULL OR method = 'CARD');

-- What an attempt is for never changes, a finished attempt is final, a captured payment's identity is fixed, and each
-- change raises the version by one. As in 012, with the issuing country among what never changes.
CREATE OR REPLACE FUNCTION gateway.guard_payment_attempt() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.attempt_id <> OLD.attempt_id OR NEW.order_id <> OLD.order_id OR NEW.client_id <> OLD.client_id
       OR NEW.method <> OLD.method OR NEW.amount_asset_key <> OLD.amount_asset_key OR NEW.amount <> OLD.amount
       OR NEW.instrument_label <> OLD.instrument_label
       OR NEW.instrument_brand IS DISTINCT FROM OLD.instrument_brand
       OR NEW.instrument_last4 IS DISTINCT FROM OLD.instrument_last4
       OR NEW.instrument_issuer_country IS DISTINCT FROM OLD.instrument_issuer_country
       OR NEW.created_at <> OLD.created_at OR NEW.expires_at <> OLD.expires_at THEN
        RAISE EXCEPTION 'what a payment attempt is for never changes' USING ERRCODE = 'PA002';
    END IF;

    IF (SELECT is_terminal FROM gateway.payment_attempt_status WHERE status = OLD.status) THEN
        RAISE EXCEPTION 'payment attempt % is over (%) and stays as it is', OLD.attempt_id, OLD.status USING ERRCODE = 'PA002';
    END IF;

    IF (OLD.captured_at IS NOT NULL AND (
            NEW.captured_at IS DISTINCT FROM OLD.captured_at
            OR NEW.provider_payment_id IS DISTINCT FROM OLD.provider_payment_id
            OR NEW.rail_reference IS DISTINCT FROM OLD.rail_reference))
       OR (OLD.recorded_on_order_at IS NOT NULL AND NEW.recorded_on_order_at IS DISTINCT FROM OLD.recorded_on_order_at) THEN
        RAISE EXCEPTION 'a captured payment''s identity never changes' USING ERRCODE = 'PA002';
    END IF;

    IF NEW.row_version <> OLD.row_version + 1 THEN
        RAISE EXCEPTION 'payment attempt % changed without raising its version by one', OLD.attempt_id USING ERRCODE = 'PA002';
    END IF;

    RETURN NEW;
END $$;

INSERT INTO ops.schema_migration (version) VALUES ('022_card_issuer_country');

COMMIT;
