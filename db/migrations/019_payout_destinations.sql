-- Merchants' payout destinations (milestone M9): the bank accounts and UPI addresses a merchant is paid in rupees into, and
-- their history. One transaction; records itself in ops.schema_migration.
--
-- The payout partner holds the account details. The gateway keeps the partner's reference and a masked form that is safe to
-- show; the database refuses a masked form with more than four digits in a row, so a whole account number can never be stored
-- here by mistake. holder_name is the name the bank holds on the account: for reviewers only.

BEGIN;

CREATE TABLE gateway.merchant_payouts (
    client_id TEXT PRIMARY KEY REFERENCES gateway.api_client (client_id),
    row_version INTEGER NOT NULL DEFAULT 0 CHECK (row_version >= 0)
);

CREATE TABLE gateway.payout_destination (
    destination_id UUID PRIMARY KEY,
    -- Registration order, also between destinations registered at the same instant.
    destination_number BIGINT GENERATED ALWAYS AS IDENTITY UNIQUE,
    client_id TEXT NOT NULL REFERENCES gateway.merchant_payouts (client_id),
    kind TEXT NOT NULL CHECK (kind IN ('BANK_ACCOUNT', 'UPI_ADDRESS')),
    provider TEXT NOT NULL CHECK (btrim(provider) <> '' AND length(provider) <= 64),
    reference TEXT NOT NULL CHECK (btrim(reference) <> '' AND length(reference) <= 128),
    display TEXT NOT NULL CHECK (btrim(display) <> '' AND length(display) <= 100 AND display !~ '[0-9]{5}'),
    holder_name TEXT NOT NULL CHECK (btrim(holder_name) <> '' AND length(holder_name) <= 200),
    name_match TEXT NOT NULL CHECK (name_match IN ('MATCHED', 'SIMILAR', 'DIFFERENT')),
    risk TEXT NOT NULL CHECK (risk IN ('LOW', 'HIGH', 'BLOCKED')),
    label TEXT CHECK (length(label) <= 100),
    status TEXT NOT NULL CHECK (status IN ('APPROVED', 'UNDER_REVIEW', 'REJECTED', 'DISABLED')),
    registered_at TIMESTAMPTZ NOT NULL,
    usable_from TIMESTAMPTZ NOT NULL CHECK (usable_from >= registered_at),
    retired_at TIMESTAMPTZ,
    -- A destination whose holder is on a sanctions or block list can never be approved.
    CONSTRAINT ck_payout_destination_not_blocked CHECK (status <> 'APPROVED' OR risk <> 'BLOCKED')
);
CREATE INDEX ix_payout_destination_client ON gateway.payout_destination (client_id, registered_at, destination_number);
CREATE INDEX ix_payout_destination_review ON gateway.payout_destination (registered_at) WHERE status = 'UNDER_REVIEW';

-- Only the status and the retirement time of a destination can change, and a closed destination stays closed: what was
-- checked (the partner's reference, the holder, the screening) is never edited.
CREATE FUNCTION gateway.guard_payout_destination() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.client_id <> OLD.client_id OR NEW.kind <> OLD.kind OR NEW.provider <> OLD.provider OR NEW.reference <> OLD.reference
       OR NEW.display <> OLD.display OR NEW.holder_name <> OLD.holder_name OR NEW.name_match <> OLD.name_match
       OR NEW.risk <> OLD.risk OR NEW.label IS DISTINCT FROM OLD.label OR NEW.registered_at <> OLD.registered_at
       OR NEW.usable_from <> OLD.usable_from THEN
        RAISE EXCEPTION 'payout destination %: only its status and retirement can change', OLD.destination_id
            USING ERRCODE = 'LG004';
    END IF;
    IF OLD.status IN ('REJECTED', 'DISABLED') AND NEW.status <> OLD.status THEN
        RAISE EXCEPTION 'payout destination % is closed', OLD.destination_id USING ERRCODE = 'LG004';
    END IF;
    IF OLD.status = 'APPROVED' AND NEW.status NOT IN ('APPROVED', 'DISABLED') THEN
        RAISE EXCEPTION 'approved payout destination % can only be disabled', OLD.destination_id USING ERRCODE = 'LG004';
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER payout_destination_guard BEFORE UPDATE ON gateway.payout_destination
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_payout_destination();
CREATE TRIGGER payout_destination_no_delete BEFORE DELETE ON gateway.payout_destination
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER payout_destination_no_truncate BEFORE TRUNCATE ON gateway.payout_destination
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();

CREATE TABLE gateway.payout_destination_action (
    destination_id UUID NOT NULL REFERENCES gateway.payout_destination (destination_id),
    sequence INTEGER NOT NULL CHECK (sequence >= 1),
    action TEXT NOT NULL CHECK (action IN ('REGISTERED', 'APPROVED', 'REJECTED', 'DISABLED')),
    actor TEXT NOT NULL CHECK (btrim(actor) <> ''),
    reason TEXT CHECK (length(reason) <= 2000),
    occurred_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (destination_id, sequence),
    -- A reviewer's approval or rejection always says why.
    CONSTRAINT ck_payout_destination_action_reason CHECK (action NOT IN ('APPROVED', 'REJECTED') OR btrim(coalesce(reason, '')) <> '')
);
CREATE TRIGGER payout_destination_action_append_only BEFORE UPDATE OR DELETE ON gateway.payout_destination_action
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER payout_destination_action_no_truncate BEFORE TRUNCATE ON gateway.payout_destination_action
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();

INSERT INTO ops.schema_migration (version) VALUES ('019_payout_destinations');

COMMIT;
